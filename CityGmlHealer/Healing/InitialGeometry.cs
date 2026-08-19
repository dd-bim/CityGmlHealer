using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlGeometry.Planes;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>Ergebnis von Phase 1 je Fläche: Ebene und Ringe aus globalen Originalpunkt-Indizes.
/// <paramref name="OriginalPointIndices"/> bleibt bewusst roher <c>int[]</c> (statt <see cref="PointIndex"/>[]):
/// die weitverbreitete <c>&gt;= 0</c>-Sentinel-Prüfung "hat dieser Vertex hier eine echte
/// Originalkoordinate" bleibt dadurch unverändert lesbar, während <see cref="Vertices"/> -- die weitaus
/// häufiger verwechselbare Identität -- als <see cref="VertexId"/>[] typsicher ist.</summary>
public sealed record VertexRing(VertexId[] Vertices, int[] OriginalPointIndices);
public sealed record SurfacePolygonData(VertexRing Exterior, VertexRing[] Holes);

/// <summary>
/// <paramref name="EffectiveSurfaceType"/> weicht vom ursprünglichen <c>Surface.SurfaceType</c> NUR
/// bei einer als tatsächlich vertikal bestätigten <see cref="SurfaceType.Roof"/>-Fläche ab (siehe
/// <see cref="InitialGeometry.TryFitPlane"/>) -- dann <see cref="SurfaceType.Wall"/>.
/// </summary>
public sealed record SurfaceRingData(Plane Plane, SurfacePolygonData[] Polygons, SurfaceType EffectiveSurfaceType);

/// <summary>
/// Phase 1 verwendet genau eine globale 3D-Deduplizierung für das GESAMTE Building (alle seine
/// BuildingParts teilen seit dem Building-weiten Anchor-Umbau ohnehin schon ein gemeinsames
/// Koordinatensystem, siehe <see cref="Building"/>-Typ-Doku). Das ursprüngliche Punktarray bleibt
/// unverändert; Ringtopologie und Plane-Fit verwenden ausschließlich die deterministischen
/// virtuellen Vertex-IDs der globalen Abbildung. <c>perSurfaceRings</c> ist über einen GLOBALEN,
/// Building-weiten Flächenindex adressiert (<see cref="Building.BuildingPartSurfaceOffsets"/>), nicht
/// mehr über den lokalen Index innerhalb eines einzelnen Teils.
/// </summary>
public static class InitialGeometry
{
    public static bool TryPrepare(in Precision precision, Building building,
        SolidMesh mesh, out SurfaceRingData?[] perSurfaceRings)
    {
        var surfaceOffsets = building.BuildingPartSurfaceOffsets();
        perSurfaceRings = new SurfaceRingData?[surfaceOffsets[^1]];

        if (!Deduplication.TryCreateMapping(building.Points, precision.Decimals, precision.PointThreshold,
            out var vertexMap))
            return false;
        mesh.SetVertexMap(vertexMap);

        for (int partIndex = 0; partIndex < building.BuildingParts.Length; partIndex++)
        {
            var buildingPart = building.BuildingParts[partIndex];
            int pointOffset = building.BuildingPartPointOffsets[partIndex];
            int globalSurfaceBase = surfaceOffsets[partIndex];
            var surfaces = buildingPart.Surfaces;

            for (int localSurfaceIndex = 0; localSurfaceIndex < surfaces.Length; localSurfaceIndex++)
            {
                var surface = surfaces[localSurfaceIndex];
                if (!surface.Quality.IsValid) continue;

                var surfaceGeometry = surface.Geometry;
                var posLists = surfaceGeometry.PosLists;
                if (!surfaceGeometry.Quality.IsValid || posLists.Length == 0) continue;

                var fitIndices = new BitSet();
                var sourceIndices = new BitSet();
                int posListStart = buildingPart.SurfacePosListIndices[localSurfaceIndex];
                bool isTriangulated = surfaceGeometry.GeometryType == GeometryType.TriangulatedSurface;
                var polygons = new List<SurfacePolygonData>(isTriangulated ? posLists.Length : 1);

                if (isTriangulated)
                {
                    // Jede PosList ist ein eigenständiges Dreieck ohne Außen-/Loch-Hierarchie -- anders
                    // als beim klassischen Polygon unten wird JEDE gültige PosList eine eigene
                    // SurfacePolygonData.
                    for (int localPosList = 0; localPosList < posLists.Length; localPosList++)
                    {
                        if (!TryCollectRing(buildingPart, vertexMap, posLists, posListStart, localPosList,
                            pointOffset, fitIndices, sourceIndices, out var ring))
                            continue;
                        polygons.Add(new SurfacePolygonData(ring, []));
                    }
                }
                else
                {
                    // PosLists[0] ist gemäß GML-Polygonmodell der Exterior-Ring. Ohne ihn darf ein
                    // Interior-Ring niemals versehentlich zum Außenring werden.
                    if (!posLists[0].Quality.IsValid)
                        continue;
                    int exteriorStart = buildingPart.PosListPointIndices[posListStart];
                    int exteriorEnd = buildingPart.PosListPointIndices[posListStart + 1];
                    if (exteriorEnd - exteriorStart < 3)
                        continue;

                    var polygonRings = new List<VertexRing>(posLists.Length);
                    for (int localPosList = 0; localPosList < posLists.Length; localPosList++)
                    {
                        if (!TryCollectRing(buildingPart, vertexMap, posLists, posListStart, localPosList,
                            pointOffset, fitIndices, sourceIndices, out var ring))
                            continue;
                        polygonRings.Add(ring);
                    }
                    if (polygonRings.Count > 0)
                        polygons.Add(new SurfacePolygonData(polygonRings[0], [.. polygonRings.Skip(1)]));
                }

                if (polygons.Count == 0 || fitIndices.Count < 3) continue;
                if (!TryFitPlane(surface.SurfaceType, in precision, building.Points,
                    fitIndices, sourceIndices, out var plane, out var effectiveType))
                    continue;
                perSurfaceRings[globalSurfaceBase + localSurfaceIndex] =
                    new SurfaceRingData(plane, [.. polygons], effectiveType);
            }
        }

        return true;
    }

    /// <summary>
    /// Sammelt einen Ring in GLOBALEN (Building-weiten) Vertex-/Originalpunkt-Indizes.
    /// <paramref name="pointOffset"/> ist <see cref="Building.BuildingPartPointOffsets"/> des
    /// jeweiligen Teils -- <paramref name="buildingPart"/>s eigene <c>PosListPointIndices</c> bleiben
    /// bewusst lokal (0-basiert relativ zu <c>buildingPart.Points</c>), müssen hier aber in globale
    /// Indizes in <c>building.Points</c> übersetzt werden, da <paramref name="vertexMap"/> und die
    /// BitSets bereits Building-weit sind.
    /// </summary>
    private static bool TryCollectRing(BuildingPart buildingPart, VertexMap vertexMap,
        PosList[] posLists, int posListStart, int localPosList, int pointOffset,
        BitSet fitIndices, BitSet sourceIndices, out VertexRing ring)
    {
        ring = null!;
        if (!posLists[localPosList].Quality.IsValid) return false;
        int globalPosList = posListStart + localPosList;
        int start = buildingPart.PosListPointIndices[globalPosList];
        int end = buildingPart.PosListPointIndices[globalPosList + 1];
        if (end - start < 3) return false;

        var vertices = new VertexId[end - start];
        var originals = new int[end - start];
        for (int localPointIndex = start; localPointIndex < end; localPointIndex++)
        {
            int originalIndex = pointOffset + localPointIndex;
            vertices[localPointIndex - start] = new VertexId(vertexMap.VertexOfPoint[originalIndex]);
            originals[localPointIndex - start] = originalIndex;
            fitIndices.Set(originalIndex);
            sourceIndices.Set(originalIndex);
        }
        ring = new VertexRing(vertices, originals);
        return true;
    }

    /// <summary>
    /// Grober Vorfilter für die Roof-Umklassifizierung unten: darf keine echte vertikale Fläche
    /// ausschließen (Nutzer-Vorgabe "keine false negatives"), muss also deutlich großzügiger sein als
    /// die tatsächliche Entscheidung. Ob sich der teurere <see cref="PlaneFit.TryVertical"/>-Aufwand
    /// überhaupt lohnt -- die eigentliche Bestätigung übernimmt <see cref="VerticalFitIsCredible"/>.
    /// </summary>
    private const double RoofVerticalCoarseThreshold = 0.5;

    /// <summary>
    /// Root-Cause-Analyse an realen <c>DDn</c>-Gebäuden (18. Juli 2026, zwei Gegenbeispiele
    /// <c>Face_00016TN_0_4</c>/<c>Face_0002Y9S_0_52</c>) zeigte: <see cref="PlaneFit.TryVertical"/>s
    /// EIGENE Erfolgsmeldung reicht NICHT als Bestätigung. Deren interne Outlier-Toleranz kann bei
    /// wenigen Punkten genügend "störende" Punkte verwerfen, um eine eigentlich klar nicht-vertikale
    /// Fläche formal durchzuwinken (Gegenbeispiel 1: 260 mm Abstand am verworfenen Punkt, weit über
    /// <c>PlaneThreshold</c>); ein rein ABSOLUTER Test von <see cref="Plane.DistanceToPoint"/> gegen
    /// <c>PlaneThreshold</c> reicht aber AUCH nicht (Gegenbeispiel 2: 15,7 mm liegt bereits unter
    /// <c>PlaneThreshold</c>=20 mm, wäre also fälschlich akzeptiert worden). Der tatsächlich
    /// tragfähige Indikator ist RELATIV: <see cref="PlaneFit.TryGeneral"/> (freie 3-DOF-Ebene) passte
    /// in BEIDEN Gegenbeispielen praktisch perfekt (Max-Fehler 0,29 mm bzw. 0,11 mm -- die Flächen
    /// SIND eben klar planar, nur eben nicht vertikal), während die erzwungene Vertikalebene um das
    /// 912-Fache bzw. 146-Fache schlechter passte. Bei einer ECHTEN (nur fehlgetaggten) vertikalen
    /// Fläche sollten freie und erzwungene Ebene dagegen nahezu gleich gut passen (Faktor nahe 1), da
    /// die freie Ebene ohnehin von selbst nahe an die Vertikale konvergiert. <paramref name="factor"/>
    /// ist bewusst keine reine Precision-Ableitung, sondern ein großzügiger, klar von beiden
    /// Gegenbeispielen (912×/146×) getrennter Sicherheitsabstand -- im Zweifel bleibt die Fläche Roof.
    /// </summary>
    private const double RoofVerticalDegradationFactor = 10.0;

    private static bool VerticalFitIsCredible(
        in Plane general, in Plane vertical, ReadOnlySpan<Vector256<double>> points, BitSet fitIndices)
    {
        double maxGeneral = 0, maxVertical = 0;
        foreach (int i in fitIndices)
        {
            maxGeneral = Math.Max(maxGeneral, Math.Abs(general.DistanceToPoint(points[i])));
            maxVertical = Math.Max(maxVertical, Math.Abs(vertical.DistanceToPoint(points[i])));
        }
        return maxVertical <= maxGeneral * RoofVerticalDegradationFactor;
    }

    /// <summary>
    /// Nutzer-Vorgabe (18. Juli 2026): eine als <see cref="SurfaceType.Roof"/> getaggte, aber
    /// tatsächlich vertikale Fläche ist eine Fehlkategorisierung in den Rohdaten -- eine Dachfläche
    /// kann physikalisch nicht senkrecht sein, das ist immer eine Wand. Ein <see cref="SurfaceType.Ground"/>
    /// braucht diese Prüfung NICHT: <see cref="PlaneFit.TryHorizontal"/> schließt eine tatsächlich
    /// vertikale Fläche bereits strukturell aus (kein horizontaler Fit möglich), eine analoge
    /// Fehlkategorisierung würde dort schon als <c>initial-geometry-failed</c> auffallen statt still
    /// durchzurutschen. Dreistufig: ein grober, bewusst zu großzügiger Vorfilter (keine false
    /// negatives) entscheidet nur, ob sich <see cref="PlaneFit.TryVertical"/> überhaupt lohnt; dessen
    /// Erfolg allein reicht NICHT (siehe <see cref="VerticalFitIsCredible"/>-Doku); erst deren
    /// zusätzliche, relative Plausibilitätsprüfung löst die Umklassifizierung tatsächlich aus.
    /// Bedingungslos angewendet (keine Rücksicht auf einen konkreten Fehlerfall) -- vereinfacht in der
    /// Folge auch <see cref="Stitching"/>s Orientierungsannahmen: eine "echte" Roof-Fläche ist danach
    /// IMMER eindeutig (nie spiegelbar) orientiert, genau wie Ground.
    /// </summary>
    private static bool TryFitPlane(SurfaceType surfaceType, in Precision precision,
        ReadOnlySpan<Vector256<double>> points, BitSet fitIndices, BitSet sourceIndices,
        out Plane plane, out SurfaceType effectiveType)
    {
        effectiveType = surfaceType;
        switch (surfaceType)
        {
            case SurfaceType.Ground:
                return PlaneFit.TryHorizontal(in precision, points, fitIndices, out plane, sourceIndices);
            case SurfaceType.Wall:
                return PlaneFit.TryVertical(in precision, points, fitIndices, out plane, sourceIndices);
            case SurfaceType.Roof:
                if (!PlaneFit.TryGeneral(in precision, points, fitIndices, out plane, sourceIndices))
                    return false;
                if (Math.Abs(plane.Normal[2]) < RoofVerticalCoarseThreshold
                    && PlaneFit.TryVertical(in precision, points, fitIndices, out var verticalPlane, sourceIndices)
                    && VerticalFitIsCredible(in plane, in verticalPlane, points, fitIndices))
                {
                    plane = verticalPlane;
                    effectiveType = SurfaceType.Wall;
                }
                return true;
            default:
                return PlaneFit.TryGeneral(in precision, points, fitIndices, out plane, sourceIndices);
        }
    }
}

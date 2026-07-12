using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer;

/// <summary>
/// Zentrale Heilungs-Pipeline: baut aus einem (potenziell fehlerhaften) <see cref="BuildingPart"/>
/// ein geschlossenes, planares Solid auf. Partial class über drei Dateien: <c>BuildingPartSolid.cs</c>
/// (Konstruktion, <see cref="TryHeal"/>-Einstiegspunkt, Loch-/Orientierungs-Rekonstruktion),
/// <c>.Surface.cs</c> (Ebenen-Merge, Vertex-Neuberechnung bei mehreren beteiligten Ebenen) und
/// <c>.Export.cs</c> (Aufbau des finalen, geheilten <see cref="BuildingPart"/>).
/// Alle Punkte werden intern relativ zu <see cref="Anchor"/> gespeichert, um bei großen
/// UTM-artigen Absolutkoordinaten numerische Stabilität in der Geometrie-Pipeline zu erhalten.
/// </summary>
public sealed partial class BuildingPartSolid
{
    #region Private helpers

    private readonly record struct PointPlaneCandidate(int SurfaceIndex, IPlane SurfacePlane, double Area);

    #endregion

    #region Fields and properties

    internal readonly Precision Precision;

    internal readonly int CityGmlFileSqlId;
    internal readonly int BuildingSqlId;

    internal readonly string BuildingGmlId;
    internal readonly string? GmlId;
    internal readonly List<Surface> InvalidSurfaces;

    internal BuildingPartError Errors;

    internal readonly Vector256<double> Anchor;

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 1: einmalig aus der initialen, global
    /// deduplizierten Punktmenge berechneter echter Schwerpunkt (Mittelwert, kein Bounding-Box-Wert
    /// wie <see cref="Anchor"/>), relativ zu <see cref="Anchor"/> gespeichert (dieselbe Konvention wie
    /// <see cref="Points"/>). Wird NIE neu berechnet, auch wenn <see cref="Points"/> später wächst
    /// (D3/D6/T4/T6a fügen neue Punkte hinzu) — genau diese Stabilität ist der Zweck: ein pro Fläche
    /// fixer, vom aktuellen Punktset dieser Fläche unabhängiger 2D-Projektions-Ursprung.
    /// </summary>
    internal readonly Vector256<double> Centroid;

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 1b (Nutzer-Erweiterung): einmalig aus den
    /// ROHEN Ground/Roof-Ringen bestimmte, normierte 2D-Richtung (Z=0) der längsten Grundriss-Kante
    /// des Solids -- dient als solid-weit fixe Referenzrichtung für die lokale 2D-Projektionsbasis
    /// jeder Fläche (statt der heutigen, bei jedem Ebenen-Refit potenziell rotierenden
    /// <c>GeneralPlane</c>-eigenen Achsen). Bei rechteckigen LOD2-Gebäudegrundrissen fällt diese
    /// Richtung typischerweise mit einer echten Wandrichtung zusammen. Einmalig aus den
    /// UNGEHEILTEN Eingangsdaten berechnet, nie neu bestimmt -- Fallback Welt-X-Achse, falls keine
    /// Ground/Roof-Kante gefunden wird (z. B. Gebäudeteil ohne Boden-/Dachfläche).
    /// </summary>
    internal readonly Vector256<double> GlobalAxis;

    internal readonly List<Vector256<double>> Points;
    internal readonly List<SurfaceType> SurfaceTypes;
    internal readonly List<string> SurfaceGmlIds;
    internal readonly List<Dictionary<string, string>> SurfaceAttributes;
    internal readonly List<SurfaceError> SurfaceErrors;
    internal readonly List<SurfaceCorrection> SurfaceCorrections;
    internal readonly List<IPlane> SurfacePlanes;
    internal readonly List<SurfaceContour> SurfaceContours;
    internal readonly List<int[]> SurfaceTriangleIndices;

    /// <summary>
    /// Design Break „Triangulations-Endspiel", Schritt T1: rein kombinatorischer Schnappschuss der
    /// Triangulation je Surface (parallel zu <see cref="SurfaceContours"/>, <c>null</c> wenn keiner
    /// verfügbar ist — z. B. für neu in <c>FindHolesAndOrientSurfaces</c> angelegte Roof-Surfaces,
    /// die keinen eigenen <see cref="Topology2D.SurfaceCheck.TryCreatePolygonPatch"/>-Aufruf
    /// durchlaufen). Rein additiv, aktuell ohne produktiven Leser.
    /// </summary>
    internal readonly List<Topology2D.Indexed.TriangulationTopology?> SurfaceTopologies;
    internal readonly BitSet TriangleMeshSurfaces;

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 2: dauerhaft gespeicherte, solid-weit fixe
    /// 2D-Rasterkoordinaten (globaler Vertex-Index → Ganzzahl-Gitterpunkt) je Fläche (parallel zu
    /// <see cref="SurfaceContours"/>). Ersetzt (perspektivisch) den heutigen transienten Rehost-Zyklus
    /// (<see cref="Topology2D.Indexed.Triangulation.TryRehost"/>): dank fixer Skala (<see cref="Precision.Decimals"/>)
    /// + fixem Ursprung (<see cref="Centroid"/>) + fixer Achse (<see cref="GlobalAxis"/>, siehe Stufe 1/1b)
    /// bleibt ein einmal eingetragener Wert gültig, solange sich weder der zugehörige 3D-Punkt bewegt
    /// noch die Ebenen-NORMALE dieser Fläche ändert (Flip/Refit/Merge) — beide Fälle sind seltener als
    /// die heutige, bei JEDEM Punktset-Wachstum nötige Neuskalierung. Wird initial in
    /// <see cref="SurfaceBuilder.TryRepairSurface"/> für die anfängliche Kontur befüllt
    /// (<see cref="BuildFixedLocalCoords2D"/>); <c>null</c>, wenn die feste Skala für diese Fläche
    /// überläuft (siehe <see cref="Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale"/>) —
    /// dann bleibt die Fläche von Stufe 2 unberührt, kein Korrektheitsrisiko (rein additiv, noch kein
    /// produktiver Leser).
    /// </summary>
    internal readonly List<Dictionary<int, Vector128<long>>?> SurfaceLocalCoords2D;

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 3: EINE gemeinsame, global vertex-indizierte
    /// Dreiecks-Adjazenz für alle Flächen dieses Solids (Ersatz-Kandidat für N separate
    /// <see cref="Topology2D.Indexed.TriangulationTopology"/>-Schnappschüsse, siehe
    /// <see cref="Topology2D.Indexed.GlobalTriangleMesh"/>-Doku für den Zweck).
    /// </summary>
    internal readonly Topology2D.Indexed.GlobalTriangleMesh GlobalMesh;

    /// <summary>
    /// Start-Dreiecksindex des Blocks jeder Fläche in <see cref="GlobalMesh"/> (parallel zu
    /// <see cref="SurfaceTopologies"/>), <c>-1</c> wenn keine Topologie verfügbar ist (identische
    /// Bedingung wie <see cref="SurfaceTopologies"/>[s] == null). Dreiecksanzahl des Blocks ergibt
    /// sich aus <see cref="SurfaceTopologies"/>[s]<c>.TriangleCount</c>.
    /// </summary>
    internal readonly List<int> SurfaceGlobalMeshStartTriangle;

    /// <summary>
    /// Ebenen-Normale zum Zeitpunkt der initialen <see cref="SurfaceLocalCoords2D"/>-Befüllung, parallel
    /// dazu geführt (Design Break „Solid-weite Dreiecksstruktur" Stufe 2). Ausschließlich für den
    /// DEBUG-Cross-Check <c>CrossCheckFixedLocalCoordsPersistence</c>: erlaubt, eine spätere
    /// Koordinatenänderung eindeutig auf eine zwischenzeitliche Ebenen-Refit-/Flip-/Merge-Änderung
    /// zurückzuführen (statt nur zu vermuten) — root-caused: 96,9 % der Änderungen (DDn) korrelieren
    /// mit einer tatsächlich (wenn auch teils nur minimal) veränderten Normale.
    /// </summary>
    internal readonly List<Vector256<double>> DebugEarlyNormal;

    internal List<BitSet> PointSurfaces;

    public int SurfaceCount => SurfaceGmlIds.Count;
    public int VertexCount => Points.Count;

    public bool IsValid => Errors == BuildingPartError.None;

    #endregion

    #region Construction

    /// <param name="anchor">
    /// Koordinatenursprung für alle internen Punkte (= globalMin aus der Deduplizierung).
    /// Alle Einträge in <see cref="Points"/> sind relativ zu diesem Wert gespeichert;
    /// bei der Ausgabe wird er wieder addiert.
    /// </param>
    private BuildingPartSolid(in Precision precision, int cityGmlFileSqlId, int buildingSqlId,
        BuildingPart buildingPart, Vector256<double> anchor, Vector256<double> centroid, Vector256<double> globalAxis)
    {
        Precision = precision;
        CityGmlFileSqlId = cityGmlFileSqlId;
        BuildingSqlId = buildingSqlId;
        BuildingGmlId = buildingPart.BuildingGmlId;
        GmlId = buildingPart.PartGmlId;
        Errors = BuildingPartError.None;

        int surfaceCapacity = buildingPart.Surfaces.Length;

        // Anchor = globales Minimum aus der upfront-Deduplizierung (wird in TryHeal gesetzt).
        // Alle Points werden relativ dazu gespeichert; beim Export wird Anchor addiert.
        Anchor = anchor;
        Centroid = centroid;
        GlobalAxis = globalAxis;

        // Capacity wird in TryHeal nach Kenntnis der tatsächlichen unique-Point-Anzahl gesetzt.
        Points = [];
        InvalidSurfaces = new List<Surface>(surfaceCapacity);

        SurfaceTypes = new List<SurfaceType>(surfaceCapacity);
        SurfaceGmlIds = new List<string>(surfaceCapacity);
        SurfaceAttributes = new List<Dictionary<string, string>>(surfaceCapacity);
        SurfaceErrors = new List<SurfaceError>(surfaceCapacity);
        SurfaceCorrections = new List<SurfaceCorrection>(surfaceCapacity);
        SurfacePlanes = new List<IPlane>(surfaceCapacity);

        SurfaceContours = new List<SurfaceContour>(surfaceCapacity);
        SurfaceTriangleIndices = new List<int[]>(surfaceCapacity);
        SurfaceTopologies = new List<Topology2D.Indexed.TriangulationTopology?>(surfaceCapacity);
        SurfaceLocalCoords2D = new List<Dictionary<int, Vector128<long>>?>(surfaceCapacity);
        DebugEarlyNormal = new List<Vector256<double>>(surfaceCapacity);
        GlobalMesh = new Topology2D.Indexed.GlobalTriangleMesh();
        SurfaceGlobalMeshStartTriangle = new List<int>(surfaceCapacity);
        TriangleMeshSurfaces = new BitSet();

        PointSurfaces = [];
    }

    #endregion

    #region Healing pipeline

    /// <summary>
    /// Versucht, ein <see cref="BuildingPart"/> zu einem geschlossenen, planaren Solid zu heilen.
    /// Ablauf: (1) alle Rohpunkte sämtlicher Surfaces sammeln, (2) global über das ganze
    /// BuildingPart deduplizieren, (3) jede Surface einzeln in eine 2D-Ebenen-Topologie überführen
    /// (<see cref="SurfaceBuilder.TryAddSurface"/>), (4) benachbarte koplanare Surfaces
    /// zusammenführen (<see cref="MergeSurfaces"/>), (5) Löcher schließen und Surfaces konsistent
    /// orientieren (<see cref="FindHolesAndOrientSurfaces"/>), (6) Vertices an Stellen mit mehreren
    /// beteiligten Ebenen neu berechnen (<see cref="RecalculatePoints"/>), (7) das finale,
    /// geheilte <see cref="BuildingPart"/> aufbauen (<see cref="TryCreateHealedBuildingPart"/>).
    /// Jeder Schritt kann sauber fehlschlagen (<c>false</c>) statt zu werfen; zusätzlich fängt ein
    /// äußeres <c>try/catch</c> auch unerwartete Exceptions ab, damit ein einzelnes fehlerhaftes
    /// BuildingPart nie die Verarbeitung weiterer Gebäude verhindert.
    /// </summary>
    /// <returns><c>true</c>, wenn die Heilung gelang; <paramref name="healedBuildingPart"/> enthält dann
    /// ein neues <see cref="BuildingPart"/> mit den geheilten Surfaces, sonst das unveränderte Original.</returns>
    public static bool TryHeal(in Precision precision, int cityGmlFileSqlId, int buildingSqlId, BuildingPart buildingPart, out BuildingPart healedBuildingPart)
    {
        healedBuildingPart = buildingPart;
        try
        {
            if (buildingPart.BuildingPartErrors != BuildingPartError.None)
            {
                return false;
            }

            var surfaces = buildingPart.Surfaces;

            // ----------------------------------------------------------------
            // Phase 1: Alle Rohpunkte sämtlicher Surfaces (inkl. fehlerhafter
            //          Polygone und Ringe) in einem flachen Puffer sammeln.
            //          Pro Surface wird der Startoffset im Puffer gemerkt, damit
            //          TryAddSurface später über das globale Mapping zugreifen kann.
            // ----------------------------------------------------------------
  
            // ----------------------------------------------------------------
            // Phase 1.5 (Design-Break M3): jede Surface auf ihre eigene, vorläufige Ebene
            //          projizieren, BEVOR die erste globale Deduplizierung läuft. Ein Punkt
            //          gehört zu einer Surface, weil er deren Ebene definiert — er sollte also
            //          (bis auf Digitalisierungsrauschen) IN dieser Ebene liegen. Wird dieses
            //          Abweichen jetzt an der Quelle korrigiert statt erst spät und inkonsistent
            //          behandelt (surface-lokaler 2D-Dedup in Triangulation.DeduplicateAndSortFirstFace,
            //          "erster gewinnt"), verschwindet die Off-Plane-Komponente, die zwei eigentlich
            //          identische Rohpunkte zuvor über die globale Toleranzgrenze trieb — die
            //          nachfolgende globale 3D-Dedup kann sie dann zuverlässig vereinigen.
            //          Rein additiv/opportunistisch: schlägt die (grobe) Ebenen-Anpassung einer
            //          Surface fehl, bleiben ihre Rohpunkte unangetastet, bestehendes Verhalten
            //          greift unverändert (Sicherheitsnetz, kein Korrektheitsrisiko).
            // ----------------------------------------------------------------
            var rawPointsSpan = buildingPart.Points.AsSpan();
            for (int si = 0; si < surfaces.Length; si++)
            {
                int polyStart = buildingPart.SurfacePolygonIndices[si];
                int polyEnd = buildingPart.SurfacePolygonIndices[si + 1];
                int ringStart = buildingPart.PolygonRingIndices[polyStart];
                int ringEnd = buildingPart.PolygonRingIndices[polyEnd + 1];
                int start = buildingPart.RingPointIndices[ringStart];
                int end = buildingPart.RingPointIndices[ringEnd + 1];
                if (end <= start)
                    continue;

                SurfaceBuilder.TryProjectRawPointsOntoOwnPlane(
                    precision, surfaces[si].SurfaceType, rawPointsSpan[start..end]);
            }

            // ----------------------------------------------------------------
            // Phase 2: Globale Deduplizierung aller Rohpunkte.
            //          globalMin wird als Anchor verwendet – alle Points werden
            //          relativ dazu gespeichert, was spätere Berechnungen
            //          (Ebenenanpassung, Projektion) numerisch stabilisiert.
            // ----------------------------------------------------------------
            if (!Deduplication.Deduplicate3dWithMean(
                    rawPointsSpan,
                    precision.Decimals, precision.PointThreshold,
                    out var globalMin, out _, out var uniquePoints, out var mapping))
            {
                return false;
            }

            // Design Break „Solid-weite Dreiecksstruktur" Stufe 1: echter Schwerpunkt der initialen,
            // deduplizierten Punktmenge, einmalig hier berechnet (analog zu globalMin/Anchor, aber
            // Mittelwert statt Minimum) -- relativ zu globalMin gespeichert, siehe Centroid-Doku.
            Vector256<double> centroidSum = Vector256<double>.Zero;
            foreach (var p in uniquePoints) centroidSum += p;
            Vector256<double> centroid = uniquePoints.Length > 0
                ? (centroidSum / Vector256.Create((double)uniquePoints.Length)) - globalMin
                : Vector256<double>.Zero;

            // Design Break „Solid-weite Dreiecksstruktur" Stufe 1b: längste Grundriss-Kante (Ground/
            // Roof, Z ignoriert) der ROHEN Eingangsringe als solid-weite Achsenrichtung, siehe
            // GlobalAxis-Doku. Fallback Welt-X, falls keine Ground/Roof-Kante existiert.
            Vector256<double> globalAxis = Vector256.Create(1.0, 0.0, 0.0, 0.0);
            double bestEdgeLenSq = -1;
            for (int si = 0; si < surfaces.Length; si++)
            {
                Surface? surface = surfaces[si];
                if (surface.SurfaceType != SurfaceType.Ground && surface.SurfaceType != SurfaceType.Roof)
                    continue;
                int polyStart = buildingPart.SurfacePolygonIndices[si];
                int polyEnd = buildingPart.SurfacePolygonIndices[si + 1];
                for (int pi = polyStart; pi < polyEnd; pi++)
                {
                    int ringStart = buildingPart.PolygonRingIndices[pi];
                    int ringEnd = buildingPart.PolygonRingIndices[pi + 1];
                    for(int ri = ringStart; ri < ringEnd; ri++)
                    {
                        int pointStart = buildingPart.RingPointIndices[ri];
                        int pointEnd = buildingPart.RingPointIndices[ri + 1];
                        int count = pointEnd - pointStart;
                        for (int i = pointStart; i < pointEnd; i++)
                        {
                            var a = rawPointsSpan[i];
                            var b = rawPointsSpan[pointStart + ((i - pointStart + 1) % count)];
                            double dx = b.GetElement(0) - a.GetElement(0);
                            double dy = b.GetElement(1) - a.GetElement(1);
                            double lenSq = (dx * dx) + (dy * dy);
                            if (lenSq > bestEdgeLenSq)
                            {
                                bestEdgeLenSq = lenSq;
                                globalAxis = Vector256.Create(dx, dy, 0.0, 0.0);
                            }
                        }
                    }
                }
            }
            if (bestEdgeLenSq > 0)
            {
                double len = Math.Sqrt(bestEdgeLenSq);
                globalAxis /= Vector256.Create(len);
            }

            // ----------------------------------------------------------------
            // Phase 3: BuildingPartSolid aufbauen.
            //          Points werden mit allen einzigartigen Punkten relativ zu
            //          globalMin vorbelegt. TryAddSurface greift über mapping[]
            //          direkt auf diese vor-dedupizierten Punkte zu.
            // ----------------------------------------------------------------
            var buildingPartSolid = new BuildingPartSolid(
                precision, cityGmlFileSqlId, buildingSqlId, buildingPart, globalMin, centroid, globalAxis);

            // Kapazität: vorhandene unique-Punkte + geschätzte Anzahl rückprojizierter Surface-Punkte
            buildingPartSolid.Points.Capacity = uniquePoints.Length;
            foreach (var p in uniquePoints)
                buildingPartSolid.Points.Add(p - globalMin);

            // ----------------------------------------------------------------
            // Phase 4: Surfaces zweiphasig auswerten (siehe SurfaceBuilder): zuerst für ALLE
            //          Surfaces die Rohring-Daten sammeln (TryCollectRawSurface, liest nur, hängt
            //          nichts an Points an), daraus das Rohring-Halbkantenmesh aufbauen (die
            //          verbindliche Quelle der Surface-Randfolgen, Design-Break Schritt 2), und
            //          erst danach jede Surface auf Basis ihrer konformen MESH-Ringe reparieren
            //          (TryRepairSurface) — die frühere surface-lokale Randvereinfachung
            //          (PolygonPure2DCleaner) entfällt, da sie die Randkonformität zwischen
            //          Nachbarflächen zerstörte (unterschiedliche 2D-Projektionen!), die danach
            //          fehleranfällig rekonstruiert werden musste (SynchronizeCollinearPoints).
            // ----------------------------------------------------------------
            var rawSurfaceData = new SurfaceBuilder.RawSurfaceData?[surfaces.Length];
            for (int si = 0; si < surfaces.Length; si++)
            {
                if (SurfaceBuilder.TryCollectRawSurface(si, buildingPartSolid, surfaces[si], mapping, out var data))
                {
                    rawSurfaceData[si] = data;
                }
            }

            if (!Topology2D.Indexed.GlobalTriangleMesh.TryBuildFromRawRings(
                    rawSurfaceData, CollectionsMarshal.AsSpan(buildingPartSolid.Points),
                    buildingPartSolid.Precision, out var rawMesh, out var rawMeshStats))
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
                goto Failed;
            }
#if DEBUG
            Topology2D.Indexed.GlobalTriangleMesh.RawMeshDiagnostics.Accumulate(rawMeshStats);
#endif

            // Konformer Ring-Feed: die Randfolgen jeder Surface kommen ab hier aus dem Mesh
            // (Duplikat-kollabiert, über alle Nachbarflächen konsistent), nicht mehr aus den
            // surface-eigenen Rohring-Kopien. Surfaces ohne einen einzigen Mesh-Ring (alle Rohringe
            // degeneriert) werden wie bisher als NoValidPolygons aussortiert.
            for (int si = 0; si < surfaces.Length; si++)
            {
                if (rawSurfaceData[si] is not { } data)
                    continue;

                if (!rawMesh.TryGetSurfaceRings(si, out var meshIndices, out var meshRingOffsets))
                {
                    rawSurfaceData[si] = null;
                    buildingPartSolid.InvalidSurfaces.Add(
                        surfaces[si] with { SurfaceErrors = SurfaceError.NoValidPolygons, Polygons = [] });
                    continue;
                }

                var meshVertices = new List<Vector256<double>>(meshIndices.Count);
                foreach (int gi in meshIndices)
                    meshVertices.Add(buildingPartSolid.Points[gi]);

                rawSurfaceData[si] = data with
                {
                    Vertices3d = meshVertices,
                    GlobalIndices = meshIndices,
                    RingOffsets = meshRingOffsets
                };
            }

            int validGroundSurfaces = 0, validRoofSurfaces = 0, validWallSurfaces = 0;
            for (int si = 0; si < surfaces.Length; si++)
            {
                if (rawSurfaceData[si] is not { } data)
                    continue;

                var surface = surfaces[si];
                if (SurfaceBuilder.TryRepairSurface(buildingPartSolid, surface, data))
                {
#if DEBUG
                    // Kernmetrik des Design-Breaks: wie oft überlebt die konforme Mesh-Randfolge
                    // die Reparatur unverändert (siehe RepairDivergenceDiagnostics)?
                    ClassifyRepairDivergence(buildingPartSolid, data);
#endif
                    switch (surface.SurfaceType)
                    {
                        case SurfaceType.Ground:
                            validGroundSurfaces++;
                            break;
                        case SurfaceType.Roof:
                            validRoofSurfaces++;
                            break;
                        case SurfaceType.Wall:
                            validWallSurfaces++;
                            break;
                    }
                }
            }

            if (validGroundSurfaces + validWallSurfaces + validRoofSurfaces == 0)
            {
                buildingPartSolid.Errors |= BuildingPartError.NoValidSurfaces;
            }
            else
            {
                if (validGroundSurfaces < 1)
                    buildingPartSolid.Errors |= BuildingPartError.MissingGroundSurface;
                if (validRoofSurfaces < 1)
                    buildingPartSolid.Errors |= BuildingPartError.MissingRoofSurface;
                if (validWallSurfaces < 3)
                    buildingPartSolid.Errors |= BuildingPartError.TooFewWallSurfaces;
            }
            if (buildingPartSolid.Errors != BuildingPartError.None)
            {
                goto Failed;
            }

            if (!buildingPartSolid.MergeSurfaces())
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
                goto Failed;
            }

#if false
            buildingPartSolid.DumpFailedDebugState(precision, suffix: "before_orient");
#endif

            if (!buildingPartSolid.FindHolesAndOrientSurfaces())
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
#if false
                buildingPartSolid.DumpFailedDebugState(precision, suffix: "failed");
#endif
                goto Failed;
            }
#if false
            buildingPartSolid.DumpFailedDebugState(precision, suffix: "before_recalc");
#endif

            if (!buildingPartSolid.RecalculatePoints())
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
#if false
                buildingPartSolid.DumpFailedDebugState(precision, suffix: "failed");
#endif
                goto Failed;
            }
#if false
            buildingPartSolid.DumpFailedDebugState(precision, suffix: "before_healing");
#endif

            if (!buildingPartSolid.TryCreateHealedBuildingPart(buildingPart, out healedBuildingPart))
            {
#if false
                buildingPartSolid.DumpFailedDebugState(precision, suffix: "failed");
#endif
                goto Failed;
            }
#if false
            buildingPartSolid.WriteObj(suffix: "healed");
#endif
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Exception during healing: {ex}");
            goto Failed;
        }
        Failed:
        healedBuildingPart = buildingPart;
        return false;
    }

    #endregion

    #region Debug helpers

#if DEBUG
    /// <summary>
    /// Batch-Diagnose (Design-Break-Kernmetrik): vergleicht pro Surface die konformen
    /// Input-Mesh-Ringe (richtungs-normalisiert) mit der von der Reparatur erzeugten Kontur.
    /// "Identisch" heißt: die Randkonformität zwischen Nachbarflächen hat die Reparatur
    /// unbeschadet überlebt — jede andere Kategorie ist potenzielle Divergenz, die später
    /// von SynchronizeCollinearPoints/Loch-Füllung kompensiert werden muss.
    /// </summary>
    public static class RepairDivergenceDiagnostics
    {
        public static int Identical;
        public static int PointsDropped;
        public static int PointsAdded;
        public static int PointsDroppedAndAdded;
        public static int SamePointsRerouted;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Reparatur-Divergenz (Input-Mesh-Ring vs. Output-Kontur, pro Surface) ===");
            Console.WriteLine($"  Identisch (Kanten exakt gleich): {Identical}");
            Console.WriteLine($"  Punkte entfernt: {PointsDropped}");
            Console.WriteLine($"  Punkte hinzugekommen: {PointsAdded}");
            Console.WriteLine($"  Punkte entfernt UND hinzugekommen: {PointsDroppedAndAdded}");
            Console.WriteLine($"  Gleiche Punktmenge, aber andere Kanten (rerouted): {SamePointsRerouted}");
        }
    }

    private static void ClassifyRepairDivergence(BuildingPartSolid solid, in SurfaceBuilder.RawSurfaceData data)
    {
        var contour = solid.SurfaceContours[^1];

        // Richtungs-normalisiert vergleichen (kleinerer Index zuerst): die Kontur kann gegenüber
        // dem Input-Ring legitim invertiert sein (Orientierung wird erst später normalisiert).
        var inEdges = new HashSet<(int, int)>(data.GlobalIndices.Count);
        var inPoints = new HashSet<int>(data.GlobalIndices.Count);
        for (int r = 0; r < data.RingOffsets.Count - 1; r++)
        {
            int start = data.RingOffsets[r];
            int end = data.RingOffsets[r + 1];
            for (int k = start; k < end; k++)
            {
                int a = data.GlobalIndices[k];
                int b = data.GlobalIndices[k + 1 == end ? start : k + 1];
                inEdges.Add(a < b ? (a, b) : (b, a));
                inPoints.Add(a);
            }
        }

        var outEdges = new HashSet<(int, int)>(contour.Edges.Count);
        foreach (var e in contour.Edges)
        {
            outEdges.Add(e.Source < e.Target ? (e.Source, e.Target) : (e.Target, e.Source));
        }

        if (inEdges.SetEquals(outEdges))
        {
            RepairDivergenceDiagnostics.Identical++;
            return;
        }

        bool dropped = false, added = false;
        foreach (int p in inPoints)
        {
            if (!contour.PointIndices.Contains(p)) { dropped = true; break; }
        }
        foreach (int p in contour.PointIndices)
        {
            if (!inPoints.Contains(p)) { added = true; break; }
        }

        if (dropped && added) RepairDivergenceDiagnostics.PointsDroppedAndAdded++;
        else if (dropped) RepairDivergenceDiagnostics.PointsDropped++;
        else if (added) RepairDivergenceDiagnostics.PointsAdded++;
        else RepairDivergenceDiagnostics.SamePointsRerouted++;
    }
#endif

#if false
    /// <summary>
    /// Rebuilds debug triangle data for valid surfaces and exports the current state as OBJ.
    /// </summary>
    private void DumpFailedDebugState(in Precision precision, string suffix)
    {
        var points3d = CollectionsMarshal.AsSpan(Points);
        for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
        {
            if (SurfaceErrors[surfaceIndex] != SurfaceError.None || SurfaceTriangleIndices[surfaceIndex].Length > 0)
            {
                continue;
            }

            if (SurfaceCheck.GetTriangles(
                    SurfaceGmlIds[surfaceIndex],
                    precision,
                    SurfacePlanes[surfaceIndex],
                    SurfaceContours[surfaceIndex],
                    points3d,
                    out int[] triangles))
            {
                SurfaceTriangleIndices[surfaceIndex] = triangles;
            }
        }

        WriteObj(null, suffix);
    }
#endif

    #endregion

    // FindHolesAndOrientSurfaces und ihre Hilfsmethoden wurden nach BuildingPartSolid.Orientation.cs
    // ausgelagert (Adjazenzgraph + BFS-Paritätspropagation statt gierigem, ordnungsabhängigem Walk).

    #region Helpers

    /// <summary>
    /// Führt paarweise benachbarte, gleichartige (Ground/Ground, Wall/Wall, Roof/Roof) und
    /// annähernd koplanare Surfaces (Diederwinkel-Cosinus ≥ 0.7071, d. h. ≤ 45°) zu einer
    /// gemeinsamen Surface zusammen. Reduziert künstlich in mehrere Flächen aufgeteilte, in
    /// Wirklichkeit zusammenhängende Fassaden-/Dachteile auf eine Surface, bevor Löcher/Ränder
    /// bestimmt werden.
    /// </summary>
    private bool MergeSurfaces()
    {
        int surfaceCount = SurfaceCount;

        for (int si = surfaceCount - 1; si > 0; si--)
        {
            if (SurfaceErrors[si] != SurfaceError.None)
                continue;
            var typeI = SurfaceTypes[si];
            var planeI = SurfacePlanes[si];
            var contourI = SurfaceContours[si];
            for (int sj = 0; sj < si; sj++)
            {
                var contourJ = SurfaceContours[sj];
                var planeJ = SurfacePlanes[sj];
                if (SurfaceErrors[sj] != SurfaceError.None
                    || typeI != SurfaceTypes[sj]
                    || !contourJ.IsConnected(contourI)
                    || planeI.DiHedralAngleCosTo(planeJ) < 0.7071)
                {
                    continue;
                }

                // Index-basierter Merge: Kandidaten werden intern aus den
                // PointIndices/OutlierIndices beider Planes aufgebaut.
                var pointSpan = CollectionsMarshal.AsSpan(Points);
                if (!planeI.TryMerge(Precision, pointSpan, planeJ, out var mergedPlane)
                    || mergedPlane == null)
                {
                    continue;
                }
                var ti = planeI.NormalDot(mergedPlane) < 0? contourI.InvertedOrientation() : contourI;
                var tj = planeJ.NormalDot(mergedPlane) < 0? contourJ.InvertedOrientation() : contourJ;

                if (!TryMergeSurfacePair(si, sj,
                    ti, tj, mergedPlane))
                {
                    if (Errors != BuildingPartError.None)
                    {
                        return false;
                    }
                    continue;
                }

#if false
                Console.WriteLine("Merged surface {0} into surface {1} during adjustment.", SurfaceGmlIds[si], SurfaceGmlIds[sj]);
#endif
                break;
            }
        }

        return true;
    }

    /// <summary>Erzeugt eine GmlId für eine neu entstandene (z. B. aus einem geschlossenen Restring gebildete) Surface, abgeleitet vom Präfix der ersten echten Surface-GmlId.</summary>
    private string NewSurfaceId()
    {
        var baseId = SurfaceGmlIds.Count > 0 ? SurfaceGmlIds[0] : $"Face_{BuildingGmlId}_";
        int lastUnderscore = baseId.LastIndexOf('_');
        return $"{baseId[..lastUnderscore]}_new_{SurfaceGmlIds.Count+1}";
    }

    /// <summary>
    /// Debug-Export: schreibt den aktuellen internen Solid-Zustand (bereits dreiecksvermascht via
    /// <see cref="SurfaceTriangleIndices"/>) als Wavefront-OBJ, unabhängig davon ob die Heilung
    /// letztlich erfolgreich war. Anders als <see cref="BuildingPart.WriteObj"/> (der das fertige,
    /// öffentliche Domänenobjekt exportiert) arbeitet dies direkt auf den internen Listen und wird
    /// nur über die auskommentierten <c>DumpFailedDebugState</c>-Aufrufe in <see cref="TryHeal"/> aktiviert.
    /// </summary>
    public bool WriteObj(string? directoryPath = null, string? suffix = null)
    {
        if (Points.Count == 0 || SurfaceGmlIds.Count == 0)
        {
            return false;
        }

        string id = $"{BuildingGmlId}{(string.IsNullOrEmpty(GmlId) ? "" : $"_{GmlId}")}";
        var filename = $"{id}{(string.IsNullOrEmpty(suffix) ? "_buildingPartSolid" : $"_{suffix}")}.obj";
        var filePath = string.IsNullOrEmpty(directoryPath) ? filename : Path.Combine(directoryPath, filename);

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
        writer.WriteLine("# BuildingPartHeal contour OBJ export");
        writer.WriteLine($"o {id}");

        var culture = CultureInfo.InvariantCulture;
        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i];
            writer.Write("v ");
            writer.Write(p[0].ToString(culture));
            writer.Write(' ');
            writer.Write(p[1].ToString(culture));
            writer.Write(' ');
            writer.WriteLine(p[2].ToString(culture));
        }

        for (int surfaceIndex = 0; surfaceIndex < SurfaceTriangleIndices.Count; surfaceIndex++)
        {
            if (SurfaceErrors[surfaceIndex] != SurfaceError.None
                || SurfaceTriangleIndices[surfaceIndex].Length < 3)
            {
                continue;
            }

            var pointIndices = SurfaceTriangleIndices[surfaceIndex].AsSpan();

            string surfaceName = surfaceIndex < SurfaceGmlIds.Count
                ? SurfaceGmlIds[surfaceIndex]
                : $"Surface_{surfaceIndex}";
            string surfaceType = surfaceIndex < SurfaceTypes.Count
                ? SurfaceTypes[surfaceIndex].ToString()
                : "Surface";

            writer.WriteLine();
            writer.WriteLine($"g {surfaceType}_{surfaceName}");
            for (int i = 0; i < pointIndices.Length; i += 3)
            {
                int a = pointIndices[i] + 1;
                int b = pointIndices[i + 1] + 1;
                int c = pointIndices[i + 2] + 1;
                writer.Write("f ");
                writer.Write(a);
                writer.Write(' ');
                writer.Write(b);
                writer.Write(' ');
                writer.WriteLine(c);
                writer.Write("l ");
                writer.Write(a);
                writer.Write(' ');
                writer.Write(b);
                writer.Write(' ');
                writer.Write(c);
                writer.Write(' ');
                writer.WriteLine(a);
            }
        }

        return true;
    }

    #endregion
}

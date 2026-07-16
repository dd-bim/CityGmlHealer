using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlGeometry.Planes;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>Ergebnis von Phase 1 je Fläche: Ebene und Ringe aus globalen Originalpunkt-Indizes.</summary>
public sealed record VertexRing(int[] Vertices, int[] OriginalPointIndices);
public sealed record SurfacePolygonData(VertexRing Exterior, VertexRing[] Holes);
public sealed record SurfaceRingData(Plane Plane, SurfacePolygonData[] Polygons);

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
                    fitIndices, sourceIndices, out var plane))
                    continue;
                perSurfaceRings[globalSurfaceBase + localSurfaceIndex] = new SurfaceRingData(plane, [.. polygons]);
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

        var vertices = new int[end - start];
        var originals = new int[end - start];
        for (int localPointIndex = start; localPointIndex < end; localPointIndex++)
        {
            int originalIndex = pointOffset + localPointIndex;
            vertices[localPointIndex - start] = vertexMap.VertexOfPoint[originalIndex];
            originals[localPointIndex - start] = originalIndex;
            fitIndices.Set(originalIndex);
            sourceIndices.Set(originalIndex);
        }
        ring = new VertexRing(vertices, originals);
        return true;
    }

    private static bool TryFitPlane(SurfaceType surfaceType, in Precision precision,
        ReadOnlySpan<Vector256<double>> points, BitSet fitIndices, BitSet sourceIndices, out Plane plane)
        => surfaceType switch
        {
            SurfaceType.Ground => PlaneFit.TryHorizontal(in precision, points, fitIndices, out plane, sourceIndices),
            SurfaceType.Wall => PlaneFit.TryVertical(in precision, points, fitIndices, out plane, sourceIndices),
            _ => PlaneFit.TryGeneral(in precision, points, fitIndices, out plane, sourceIndices),
        };
}

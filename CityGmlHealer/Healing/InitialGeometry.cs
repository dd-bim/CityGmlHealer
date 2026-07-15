using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlGeometry.Planes;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>Ergebnis von Phase 1 je Fläche: Ebene und Ringe aus globalen Originalpunkt-Indizes.</summary>
public sealed record VertexRing(int[] Vertices, int[] OriginalPointIndices);
public sealed record SurfaceRingData(Plane Plane, List<VertexRing> Rings);

/// <summary>
/// Phase 1 verwendet genau eine globale 3D-Deduplizierung für das gesamte BuildingPart. Das
/// ursprüngliche Punktarray bleibt unverändert; Ringtopologie und Plane-Fit verwenden ausschließlich
/// die deterministischen virtuellen Vertex-IDs der globalen Abbildung.
/// </summary>
public static class InitialGeometry
{
    public static bool TryPrepare(in Precision precision, BuildingPart buildingPart,
        SolidMesh mesh, out SurfaceRingData?[] perSurfaceRings)
    {
        var surfaces = buildingPart.Surfaces;
        perSurfaceRings = new SurfaceRingData?[surfaces.Length];

        if (!Deduplication.TryCreateMapping(buildingPart.Points, precision.Decimals, precision.PointThreshold,
            out var vertexMap))
            return false;
        mesh.SetVertexMap(vertexMap);

        for (int surfaceIndex = 0; surfaceIndex < surfaces.Length; surfaceIndex++)
        {
            var surface = surfaces[surfaceIndex];
            if (!surface.Quality.IsValid) continue;

            var rings = new List<VertexRing>();
            var fitIndices = new BitSet();
            var sourceIndices = new BitSet();
            int polygonStart = buildingPart.SurfacePolygonIndices[surfaceIndex];

            for (int localPolygon = 0; localPolygon < surface.Polygons.Length; localPolygon++)
            {
                int polygonIndex = polygonStart + localPolygon;
                var polygon = surface.Polygons[localPolygon];
                int ringStart = buildingPart.PolygonRingIndices[polygonIndex];

                for (int localRing = 0; localRing < polygon.LinearRings.Length; localRing++)
                {
                    if (!polygon.LinearRings[localRing].Quality.IsValid) continue;
                    int globalRing = ringStart + localRing;
                    int start = buildingPart.RingPointIndices[globalRing];
                    int end = buildingPart.RingPointIndices[globalRing + 1];
                    if (end - start < 3) continue;

                    var vertices = new int[end - start];
                    var originals = new int[end - start];
                    for (int originalIndex = start; originalIndex < end; originalIndex++)
                    {
                        vertices[originalIndex - start] = vertexMap.VertexOfPoint[originalIndex];
                        originals[originalIndex - start] = originalIndex;
                        fitIndices.Set(originalIndex);
                        sourceIndices.Set(originalIndex);
                    }
                    rings.Add(new VertexRing(vertices, originals));
                }
            }

            if (rings.Count == 0 || fitIndices.Count < 3) continue;
            if (!TryFitPlane(surface.SurfaceType, in precision, buildingPart.Points,
                fitIndices, sourceIndices, out var plane))
                continue;
            perSurfaceRings[surfaceIndex] = new SurfaceRingData(plane, rings);
        }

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

using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>Ergebnis von Phase 1 je Fläche: gefittete Ebene + globale Punktindizes je Ring (Ring[0] = Außenring).</summary>
public sealed record SurfaceRingData(Plane Plane, List<int[]> Rings);

/// <summary>
/// Phase 1: alle Rohpunkte aller Flächen global 3D-deduplizieren (Bucket-Hashing über
/// <see cref="Precision.PointThreshold"/>, korrekt für Punktpaare, die knapp über einer
/// Bucket-Grenze liegen -- 3x3x3-Nachbarschaftssuche statt reinem Hash-Bucket-Vergleich), danach je
/// Fläche eine <see cref="Plane"/> fitten (<see cref="PlaneFit"/>, Art nach <see cref="SurfaceType"/>).
/// Einzige Stelle (neben <see cref="CoordinateRepair"/> am Ende) an der <see cref="SolidMesh.Points"/>
/// befüllt/verändert wird.
/// </summary>
public static class Dedup
{
    public static bool TryCollectAndDeduplicate(
        in Precision precision,
        BuildingPart buildingPart,
        SolidMesh mesh,
        out SurfaceRingData?[] perSurfaceRings)
    {
        var surfaces = buildingPart.Surfaces;
        perSurfaceRings = new SurfaceRingData?[surfaces.Length];

        mesh.Anchor = buildingPart.Anchor;

        double cell = Math.Max(precision.PointThreshold, 1e-9);
        double thresholdSq = precision.PointThresholdSquared;
        var buckets = new Dictionary<(long, long, long), List<int>>();

        // Rohringe je Flaeche einsammeln + global deduplizieren, Ergebnis direkt als globale
        // Punktindizes je Ring ablegen (RingIndices[surface][ring] = int[]).
        var ringIndicesPerSurface = new List<int[]>?[surfaces.Length];
        var sourceIndicesPerSurface = new BitSet?[surfaces.Length];

        for (int si = 0; si < surfaces.Length; si++)
        {
            var surface = surfaces[si];
            if (!surface.Quality.IsValid)
                continue;
            var rings = new List<int[]>();
            var sourceIndices = new BitSet();
            int polygonStart = buildingPart.SurfacePolygonIndices[si];
            for (int localPolygon = 0; localPolygon < surface.Polygons.Length; localPolygon++)
            {
                int polygonIndex = polygonStart + localPolygon;
                var polygon = surface.Polygons[localPolygon];
                int ringStart = buildingPart.PolygonRingIndices[polygonIndex];
                for (int localRing = 0; localRing < polygon.LinearRings.Length; localRing++)
                {
                    if (!polygon.LinearRings[localRing].Quality.IsValid)
                        continue;
                    int globalRing = ringStart + localRing;
                    int pointStart = buildingPart.RingPointIndices[globalRing];
                    int pointEnd = buildingPart.RingPointIndices[globalRing + 1];
                    if (pointEnd - pointStart < 3)
                        continue;
                    var indices = new int[pointEnd - pointStart];
                    for (int i = pointStart; i < pointEnd; i++)
                    {
                        sourceIndices.Set(i);
                        indices[i - pointStart] = DeduplicateOnePoint(mesh, buckets,
                            buildingPart.Points[i], cell, thresholdSq);
                    }
                    rings.Add(indices);
                }
            }

            if (rings.Count > 0)
            {
                ringIndicesPerSurface[si] = rings;
                sourceIndicesPerSurface[si] = sourceIndices;
            }
        }

        var pointSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(mesh.Points);

        for (int si = 0; si < surfaces.Length; si++)
        {
            if (ringIndicesPerSurface[si] is not { } rings || rings.Count == 0)
                continue;

            var candidates = new BitSet();
            foreach (var ring in rings)
                foreach (int idx in ring)
                    candidates.Add(idx);

            if (!TryFitPlane(surfaces[si].SurfaceType, in precision, pointSpan, candidates,
                sourceIndicesPerSurface[si]!, out var plane))
                continue;

            perSurfaceRings[si] = new SurfaceRingData(plane, rings);
        }

        return true;
    }

    private static bool TryFitPlane(
        SurfaceType surfaceType,
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        BitSet candidates,
        BitSet sourceIndices,
        out Plane plane)
    {
        var kind = surfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General,
        };

        bool ok = kind switch
        {
            PlaneKind.Horizontal => PlaneFit.TryHorizontal(in precision, points, candidates, out plane, sourceIndices),
            PlaneKind.Vertical => PlaneFit.TryVertical(in precision, points, candidates, out plane, sourceIndices),
            _ => PlaneFit.TryGeneral(in precision, points, candidates, out plane, sourceIndices),
        };

        return ok;
    }

    private static int DeduplicateOnePoint(
        SolidMesh mesh,
        Dictionary<(long, long, long), List<int>> buckets,
        Vector256<double> point,
        double cell,
        double thresholdSq)
    {
        long bx = (long)Math.Floor(point[0] / cell);
        long by = (long)Math.Floor(point[1] / cell);
        long bz = (long)Math.Floor(point[2] / cell);

        for (long dx = -1; dx <= 1; dx++)
        for (long dy = -1; dy <= 1; dy++)
        for (long dz = -1; dz <= 1; dz++)
        {
            if (!buckets.TryGetValue((bx + dx, by + dy, bz + dz), out var candidates))
                continue;

            foreach (int idx in candidates)
            {
                var diff = mesh.Points[idx] - point;
                if (Vector256.Dot(diff, diff) <= thresholdSq)
                    return idx;
            }
        }

        int newIndex = mesh.Points.Count;
        mesh.Points.Add(point);
        var key = (bx, by, bz);
        if (!buckets.TryGetValue(key, out var list))
            buckets[key] = list = [];
        list.Add(newIndex);
        return newIndex;
    }
}

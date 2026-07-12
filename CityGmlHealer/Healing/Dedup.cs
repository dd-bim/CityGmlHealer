using CityGmlElements.Elements;
using CityGmlElements.Errors;
using CityGmlElements.Healing;

using CityGmlGeometry;
using CityGmlGeometry.Plane2;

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

        mesh.Anchor = ComputeAnchor(surfaces);

        double cell = Math.Max(precision.PointThreshold, 1e-9);
        double thresholdSq = precision.PointThresholdSquared;
        var buckets = new Dictionary<(long, long, long), List<int>>();

        // Rohringe je Flaeche einsammeln + global deduplizieren, Ergebnis direkt als globale
        // Punktindizes je Ring ablegen (RingIndices[surface][ring] = int[]).
        var ringIndicesPerSurface = new List<int[]>?[surfaces.Length];

        for (int si = 0; si < surfaces.Length; si++)
        {
            // Erster, flaechen-eigener Heilungsschritt (CityGmlElements.Healing.SurfaceHealing, Nutzer-
            // Idee): Ringpunkte lokal bereinigen (aufeinanderfolgende Fast-Duplikate mitteln, Ebene neu
            // fitten, alle Punkte darauf snappen) BEVOR sie global ueber Flaechengrenzen hinweg
            // dedupliziert werden -- reduziert Digitalisierungsrauschen dort, wo es entsteht, statt es
            // erst als scheinbare solid-weite Mehrdeutigkeit (Non-Manifold, fehlgeschlagenes globales
            // Ebenen-Fitting) sichtbar werden zu lassen. Punkte danach bereits ANKER-RELATIV.
            if (!SurfaceHealing.TryHealSurface(in precision, surfaces[si], mesh.Anchor, out var healedSurface))
                continue;

            var rings = new List<int[]>();

            foreach (var polygon in healedSurface.Polygons)
            {
                foreach (var ring in polygon.LinearRings)
                {
                    if (ring.Points.Length < 3)
                        continue;

                    var indices = new int[ring.Points.Length];
                    for (int i = 0; i < ring.Points.Length; i++)
                        indices[i] = DeduplicateOnePoint(mesh, buckets, ring.Points[i], cell, thresholdSq);
                    rings.Add(indices);
                }
            }

            if (rings.Count > 0)
                ringIndicesPerSurface[si] = rings;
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

            if (!TryFitPlane(surfaces[si].SurfaceType, in precision, pointSpan, candidates, out var plane))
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
            PlaneKind.Horizontal => PlaneFit.TryHorizontal(in precision, points, candidates, out plane, out _, out _),
            PlaneKind.Vertical => PlaneFit.TryVertical(in precision, points, candidates, out plane, out _, out _),
            _ => PlaneFit.TryGeneral(in precision, points, candidates, out plane, out _, out _),
        };

        return ok;
    }

    /// <summary>Bounding-Box-Mitte aller Roh-Ringpunkte -- reiner Lesevorgang, keine Fehlerbehandlung noetig (bei 0 Punkten bleibt Anchor 0, spaeter bricht die eigentliche Ring-Sammlung sowieso mit &lt;3 Punkten ab).</summary>
    private static Vector256<double> ComputeAnchor(Surface[] surfaces)
    {
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
        foreach (var surface in surfaces)
            foreach (var polygon in surface.Polygons)
                foreach (var ring in polygon.LinearRings)
                    foreach (var p in ring.Points)
                    {
                        min = Vector256.Min(min, p);
                        max = Vector256.Max(max, p);
                    }

        return min[0] > max[0] ? Vector256<double>.Zero : (min + max) * 0.5;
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

using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 7: bestimmt genau eine bereits auf <see cref="Precision.Decimals"/> gerundete Koordinate
/// fuer jede im Mesh verwendete virtuelle Vertex-ID. Hoechstens drei aktive Ebenengrenzen erzeugen
/// einen Kandidaten; gueltig ist er aber nur, wenn er INNERHALB der durch die Dezimalrundung
/// verursachten Distanzgrenze ALLER weiterhin verbindlichen anliegenden Ebenen liegt.
///
/// Existiert kein gemeinsamer Rasterpunkt, werden Plane-Zwaenge global und deterministisch gelockert:
/// bereits dreieckige Polygone zuerst, danach synthetische Lochflaechen, Roof, Ground und erst zuletzt
/// Wall; innerhalb derselben Klasse gewinnt die kleinere Flaeche. Ein nicht dreieckiger gelockerter
/// Block wird beim Export als mehrere Dreieckspolygone derselben semantischen Surface ausgegeben.
/// </summary>
public static class CoordinateRepair
{
    private readonly record struct PlaneEquation(Vector256<double> Normal, double D, double Tolerance);

    public static bool TryRecalculateMultiPlanePoints(in Precision precision, SolidMesh mesh)
    {
        var incidentBlocks = CollectIncidentBlocks(mesh);
        var areaCache = new Dictionary<int, double>();
        int relaxationGuard = mesh.Blocks.Count + 1;

        while (relaxationGuard-- > 0)
        {
            var failedVertices = new List<int>();
            foreach (var (vertex, blocks) in incidentBlocks.OrderBy(static item => item.Key))
            {
                if (!TryResolveVertex(in precision, mesh, vertex, blocks, out var resolved))
                {
                    failedVertices.Add(vertex);
                    continue;
                }
                mesh.SetResolvedPoint(vertex, resolved);
            }

            if (failedVertices.Count == 0)
            {
                if (!ValidateAll(in precision, mesh, incidentBlocks))
                    return false;
#if DEBUG
                foreach (var (vertex, blocks) in incidentBlocks)
                {
                    var delta = mesh.GetFinalPoint(mesh.Blocks[blocks[0]], vertex) - mesh.GetSearchPoint(vertex);
                    if (Vector256.Dot(delta, delta) > precision.DecimalsThresholdSquared)
                        HealerDiagnostics.CoordinateRepairApplied++;
                }
#endif
                return true;
            }

            if (!TrySelectConstraintToRelax(mesh, incidentBlocks, failedVertices, areaCache, out var block))
            {
#if DEBUG
                HealerDiagnostics.CoordinateRepairFailed++;
#endif
                return false;
            }

            block.PlaneConstraintRelaxed = true;
#if DEBUG
            HealerDiagnostics.CoordinatePlaneConstraintsRelaxed++;
#endif
            if (!IsTrianglePolygon(mesh, block))
            {
                block.ExportAsTriangles = true;
#if DEBUG
                HealerDiagnostics.CoordinateSurfacesTriangulated++;
#endif
            }
        }

#if DEBUG
        HealerDiagnostics.CoordinateRepairFailed++;
#endif
        return false;
    }

    /// <summary>
    /// Alle realen Dreiecksvertices werden erfasst, nicht nur Surface-Raender. Das ist fuer spaeter
    /// trianguliert exportierte Bloecke wichtig, da deren CDT auch echte Interieurvertices enthalten
    /// kann. Pro Block wird jede Vertex-ID nur einmal eingetragen.
    /// </summary>
    private static Dictionary<int, List<int>> CollectIncidentBlocks(SolidMesh mesh)
    {
        var result = new Dictionary<int, List<int>>();
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;
            var seen = new BitSet(mesh.VertexCount);
            foreach (int triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                int baseVertex = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertex = mesh.TriVerts[baseVertex + corner];
                    if (vertex == SolidMesh.GhostVertex || !seen.Add(vertex))
                        continue;
                    if (!result.TryGetValue(vertex, out var blocks))
                        result[vertex] = blocks = [];
                    blocks.Add(block.Index);
                }
            }
        }
        return result;
    }

    private static bool TryResolveVertex(
        in Precision precision,
        SolidMesh mesh,
        int vertex,
        List<int> blockIndices,
        out Vector256<double> resolved)
    {
        double quantum = precision.DecimalsThreshold;
        var equations = new List<PlaneEquation>(blockIndices.Count);
        foreach (int blockIndex in blockIndices)
        {
            var block = mesh.Blocks[blockIndex];
            if (block.PlaneConstraintRelaxed)
                continue;
            var normal = block.Plane.Normal;
            double tolerance = 0.5 * quantum
                * (Math.Abs(normal[0]) + Math.Abs(normal[1]) + Math.Abs(normal[2]));
            equations.Add(new PlaneEquation(normal, block.Plane.D, tolerance));
        }

        var current = mesh.GetSearchPoint(vertex);
        double maxMovementSquared = Math.Max(1, Math.Min(3, equations.Count))
            * precision.PointThresholdSquared;
        double scale = double.Exp10(precision.Decimals);
        var keys = new HashSet<(long x, long y, long z)>();
        bool found = false;
        double bestDistanceSquared = double.MaxValue;
        var bestPoint = Vector256<double>.Zero;

        void Consider(Vector256<double> candidate)
        {
            if (!TryRoundToGrid(candidate, scale, out var rounded, out var key) || !keys.Add(key))
                return;
            var delta = rounded - current;
            double distanceSquared = Vector256.Dot(delta, delta);
            if (distanceSquared > maxMovementSquared || !SatisfiesAll(rounded, equations, quantum))
                return;
            if (!found || distanceSquared < bestDistanceSquared
                || (distanceSquared == bestDistanceSquared && LexicographicallyBefore(key, bestPoint, scale)))
            {
                found = true;
                bestDistanceSquared = distanceSquared;
                bestPoint = rounded;
            }
        }

        Consider(current);

        // Die Projektion auf einen konvexen Schnitt von Ebenen-Slabs wird in R3 von hoechstens drei
        // aktiven Grenzen bestimmt. Neben beiden Slab-Grenzen wird auch die Mittelebene betrachtet;
        // sie liefert bei exakt konsistenten Eingaben den stabilsten Rasterkandidaten.
        for (int a = 0; a < equations.Count; a++)
        {
            var first = equations[a];
            for (int sideA = -1; sideA <= 1; sideA++)
            {
                double da = first.D + (sideA * first.Tolerance);
                double distance = Vector256.Dot(first.Normal, current) - da;
                Consider(Vector256.FusedMultiplyAdd(first.Normal, Vector256.Create(-distance), current));
            }

            for (int b = a + 1; b < equations.Count; b++)
            {
                var second = equations[b];
                for (int sideA = -1; sideA <= 1; sideA++)
                for (int sideB = -1; sideB <= 1; sideB++)
                {
                    double da = first.D + (sideA * first.Tolerance);
                    double db = second.D + (sideB * second.Tolerance);
                    if (TryIntersectTwo(first.Normal, da, second.Normal, db, current, out var point))
                        Consider(point);
                }

                for (int c = b + 1; c < equations.Count; c++)
                {
                    var third = equations[c];
                    for (int sideA = -1; sideA <= 1; sideA++)
                    for (int sideB = -1; sideB <= 1; sideB++)
                    for (int sideC = -1; sideC <= 1; sideC++)
                    {
                        double da = first.D + (sideA * first.Tolerance);
                        double db = second.D + (sideB * second.Tolerance);
                        double dc = third.D + (sideC * third.Tolerance);
                        if (TryIntersectThree(first.Normal, da, second.Normal, db,
                            third.Normal, dc, out var point))
                            Consider(point);
                    }
                }
            }
        }

        resolved = bestPoint;
        return found;
    }

    private static bool TryRoundToGrid(
        Vector256<double> point,
        double scale,
        out Vector256<double> rounded,
        out (long x, long y, long z) key)
    {
        double sx = Math.Round(point[0] * scale, MidpointRounding.ToEven);
        double sy = Math.Round(point[1] * scale, MidpointRounding.ToEven);
        double sz = Math.Round(point[2] * scale, MidpointRounding.ToEven);
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || !double.IsFinite(sz)
            || sx < long.MinValue || sx > long.MaxValue
            || sy < long.MinValue || sy > long.MaxValue
            || sz < long.MinValue || sz > long.MaxValue)
        {
            rounded = default;
            key = default;
            return false;
        }
        key = ((long)sx, (long)sy, (long)sz);
        rounded = Vector256.Create(sx / scale, sy / scale, sz / scale, 0.0);
        return true;
    }

    private static bool SatisfiesAll(
        Vector256<double> point, List<PlaneEquation> equations, double quantum)
    {
        double numericalSlack = Math.Max(1e-12, quantum * 1e-9);
        foreach (var equation in equations)
        {
            double residual = Math.Abs(Vector256.Dot(equation.Normal, point) - equation.D);
            if (residual > equation.Tolerance + numericalSlack)
                return false;
        }
        return true;
    }

    private static bool TryIntersectTwo(
        Vector256<double> n1, double d1,
        Vector256<double> n2, double d2,
        Vector256<double> near,
        out Vector256<double> point)
    {
        var direction = n1.CrossProduct(n2);
        double lengthSquared = Vector256.Dot(direction, direction);
        if (lengthSquared < 1e-12)
        {
            point = default;
            return false;
        }
        double inverse = 1.0 / lengthSquared;
        var anchor = Vector256.FusedMultiplyAdd(n2.CrossProduct(direction), Vector256.Create(d1 * inverse),
            direction.CrossProduct(n1) * (d2 * inverse));
        double t = Vector256.Dot(direction, near - anchor) * inverse;
        point = Vector256.FusedMultiplyAdd(direction, Vector256.Create(t), anchor);
        return true;
    }

    private static bool TryIntersectThree(
        Vector256<double> n1, double d1,
        Vector256<double> n2, double d2,
        Vector256<double> n3, double d3,
        out Vector256<double> point)
    {
        var c23 = n2.CrossProduct(n3);
        double determinant = Vector256.Dot(n1, c23);
        if (Math.Abs(determinant) < 1e-12)
        {
            point = default;
            return false;
        }
        double inverse = 1.0 / determinant;
        point = Vector256.FusedMultiplyAdd(c23, Vector256.Create(d1 * inverse),
            Vector256.FusedMultiplyAdd(n3.CrossProduct(n1), Vector256.Create(d2 * inverse),
                n1.CrossProduct(n2) * (d3 * inverse)));
        return true;
    }

    private static bool LexicographicallyBefore(
        (long x, long y, long z) candidate, Vector256<double> currentBest, double scale)
    {
        var best = (
            x: (long)Math.Round(currentBest[0] * scale, MidpointRounding.ToEven),
            y: (long)Math.Round(currentBest[1] * scale, MidpointRounding.ToEven),
            z: (long)Math.Round(currentBest[2] * scale, MidpointRounding.ToEven));
        return candidate.x < best.x
            || (candidate.x == best.x && (candidate.y < best.y
                || (candidate.y == best.y && candidate.z < best.z)));
    }

    private static bool TrySelectConstraintToRelax(
        SolidMesh mesh,
        Dictionary<int, List<int>> incidentBlocks,
        List<int> failedVertices,
        Dictionary<int, double> areaCache,
        out SurfaceBlock selected)
    {
        selected = null!;
        var candidateIndices = new HashSet<int>();
        foreach (int vertex in failedVertices)
        {
            foreach (int blockIndex in incidentBlocks[vertex])
                if (!mesh.Blocks[blockIndex].PlaneConstraintRelaxed)
                    candidateIndices.Add(blockIndex);
        }

        int bestRank = int.MaxValue;
        double bestArea = double.MaxValue;
        foreach (int blockIndex in candidateIndices.Order())
        {
            var block = mesh.Blocks[blockIndex];
            bool triangle = IsTrianglePolygon(mesh, block);
            int rank = triangle ? 0 : block.SurfaceType switch
            {
                SurfaceType.None => 1,
                SurfaceType.Roof => 2,
                SurfaceType.Ground => 3,
                _ => 4,
            };
            if (!areaCache.TryGetValue(blockIndex, out double area))
                areaCache[blockIndex] = area = ComputeBlockArea(mesh, block);
            if (rank > bestRank || (rank == bestRank && area >= bestArea))
                continue;
            bestRank = rank;
            bestArea = area;
            selected = block;
        }
        return selected is not null;
    }

    private static bool IsTrianglePolygon(SolidMesh mesh, SurfaceBlock block)
    {
        if (block.ExteriorBoundaryRingStarts.Count != 1 || block.InteriorBoundaryRingStarts.Count != 0)
            return false;
        return Stitching.TryCollectFixedRing(mesh, block,
            block.ExteriorBoundaryRingStarts[0], out var ring) && ring.Length == 3;
    }

    private static double ComputeBlockArea(SolidMesh mesh, SurfaceBlock block)
    {
        double area = 0.0;
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseVertex = triangle * 3;
            var a = mesh.GetSurfacePoint(block, mesh.TriVerts[baseVertex]);
            var b = mesh.GetSurfacePoint(block, mesh.TriVerts[baseVertex + 1]);
            var c = mesh.GetSurfacePoint(block, mesh.TriVerts[baseVertex + 2]);
            var cross = (b - a).CrossProduct(c - a);
            area += 0.5 * Math.Sqrt(Vector256.Dot(cross, cross));
        }
        return area;
    }

    private static bool ValidateAll(
        in Precision precision,
        SolidMesh mesh,
        Dictionary<int, List<int>> incidentBlocks)
    {
        double quantum = precision.DecimalsThreshold;
        foreach (var (vertex, blocks) in incidentBlocks)
        {
            var point = mesh.GetFinalPoint(mesh.Blocks[blocks[0]], vertex);
            foreach (int blockIndex in blocks)
            {
                var block = mesh.Blocks[blockIndex];
                if (block.PlaneConstraintRelaxed)
                    continue;
                var normal = block.Plane.Normal;
                double tolerance = 0.5 * quantum
                    * (Math.Abs(normal[0]) + Math.Abs(normal[1]) + Math.Abs(normal[2]));
                if (Math.Abs(block.Plane.DistanceToPoint(point)) > tolerance + Math.Max(1e-12, quantum * 1e-9))
                    return false;
            }
        }
        return true;
    }
}

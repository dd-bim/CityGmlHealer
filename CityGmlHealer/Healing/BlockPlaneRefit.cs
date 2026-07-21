using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Pre-CR-Korrektur: Ebenen an aktuelle Mesh-Search-Punkte anbinden und — nur als Ausnahme —
/// klar nicht-planare Walls in koplanare Dreiecks-Patches zerlegen.
///
/// <b>Wall-Plane-Split ist Ausnahme, nicht Regel:</b> greift nur wenn max. Residuum einer Wall
/// deutlich über PlaneThreshold liegt und die Dreiecke in ≥2 koplanare Vertikal-Gruppen zerfallen.
/// Jeder Split wird im <see cref="HealingLog"/> und als <c>RE_S_WALL_PLANE_SPLIT</c> dokumentiert.
/// </summary>
internal static class BlockPlaneRefit
{
    /// <summary>
    /// Residuum-Schwelle für den Ausnahme-Split: deutlich über normalem Plane-Fit-Rauschen.
    /// Darunter bleibt die Wall ungesplittet (normale CR-Pfad).
    /// </summary>
    private const double WallSplitMinResidualMeters = 0.08;

    public static int RefitFromMesh(in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        int updated = RefitAllBlockPlanes(in precision, mesh);
        int splits = SplitNonPlanarWallsException(in precision, mesh, log);
        if (splits > 0)
            updated += RefitAllBlockPlanes(in precision, mesh);
        return updated;
    }

    /// <summary>
    /// Vereinigt Vertical-Ebenen paralleler Walls derselben Solid-Komponente.
    ///
    /// Clustering: einseitige Nähe (eine Fläche liegt auf der Ebene der anderen ≤ tol).
    /// Zuweisung: nur wenn eine Winner-Ebene <b>alle</b> Cluster-Mitglieder abdeckt;
    /// sonst Skip (Fail-Closed). Extrusion bevorzugt.
    ///
    /// <b>Nicht</b> Exclusive-Snap (bricht Multi-Plane-Ecken) und <b>nicht</b> greedy
    /// Pair-Flip (Oszillation). g4s Surface 17 bleibt bei ~3–9 mm non-planar und wird
    /// bewusst von SolidValidation abgelehnt — Daten/Dedup-Konflikt, kein stiller Erfolg.
    /// </summary>
    public static int UnifyNearlyParallelWallPlanes(in Precision precision, SolidMesh mesh)
    {
        double unifyTol = WallUnifyMaxResidual(in precision);
        var walls = new List<int>();
        for (int i = 0; i < mesh.Blocks.Count; i++)
        {
            var b = mesh.Blocks[i];
            if (b.SurfaceType == SurfaceType.Wall && b.TriangleIndices.Count > 0 && b.ComponentId >= 0)
                walls.Add(i);
        }
        if (walls.Count < 2)
            return 0;

        var parent = new int[walls.Count];
        for (int i = 0; i < parent.Length; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b)
                parent[b] = a;
        }

        for (int i = 0; i < walls.Count; i++)
        {
            var a = mesh.Blocks[walls[i]];
            var planeA = EffectiveWallPlane(mesh, a);
            for (int j = i + 1; j < walls.Count; j++)
            {
                var b = mesh.Blocks[walls[j]];
                if (a.ComponentId != b.ComponentId)
                    continue;
                var planeB = EffectiveWallPlane(mesh, b);
                if (Math.Abs(Vector256.Dot(planeA.n, planeB.n)) < 0.98)
                    continue;
                double resAB = MaxBlockResidualToNormalD(mesh, a, planeB.n, planeB.d);
                double resBA = MaxBlockResidualToNormalD(mesh, b, planeA.n, planeA.d);
                if (resAB > unifyTol && resBA > unifyTol)
                    continue;
                Union(i, j);
            }
        }

        var clusters = new Dictionary<int, List<int>>();
        for (int i = 0; i < walls.Count; i++)
        {
            int r = Find(i);
            if (!clusters.TryGetValue(r, out var list))
                clusters[r] = list = [];
            list.Add(walls[i]);
        }

        int updated = 0;
        foreach (var members in clusters.Values)
        {
            if (members.Count < 2)
                continue;

            int winnerIdx = -1;
            double bestMaxRes = double.MaxValue;
            int bestScore = int.MinValue;
            foreach (int bi in members)
            {
                var cand = mesh.Blocks[bi];
                var (n, d) = EffectiveWallPlane(mesh, cand);
                double maxRes = 0;
                bool allFit = true;
                foreach (int bj in members)
                {
                    double r = MaxBlockResidualToNormalD(mesh, mesh.Blocks[bj], n, d);
                    if (r > unifyTol)
                    {
                        allFit = false;
                        break;
                    }
                    maxRes = Math.Max(maxRes, r);
                }
                if (!allFit)
                    continue;
                int score = CandidateScore(cand);
                if (score > bestScore
                    || (score == bestScore && maxRes < bestMaxRes)
                    || (score == bestScore && Math.Abs(maxRes - bestMaxRes) < 1e-12
                        && (winnerIdx < 0 || bi < winnerIdx)))
                {
                    bestScore = score;
                    bestMaxRes = maxRes;
                    winnerIdx = bi;
                }
            }

            if (winnerIdx < 0)
            {
                DebugCr(
                    $"wall-plane-unify skip size={members.Count}: no common plane ≤{unifyTol:F3}m");
                continue;
            }

            var winner = mesh.Blocks[winnerIdx];
            var canonPlane = winner.Plane;
            int clusterUpdates = 0;
            foreach (int bi in members)
            {
                var block = mesh.Blocks[bi];
                bool changed = false;
                if (!PlanesNearlyEqual(block.Plane, canonPlane))
                {
                    block.Plane = canonPlane;
                    changed = true;
                }
                if (winner.HasExtrusionGroundEdge
                    && (block.ExtrusionGroundVertexA != winner.ExtrusionGroundVertexA
                        || block.ExtrusionGroundVertexB != winner.ExtrusionGroundVertexB))
                {
                    block.ExtrusionGroundVertexA = winner.ExtrusionGroundVertexA;
                    block.ExtrusionGroundVertexB = winner.ExtrusionGroundVertexB;
                    changed = true;
                }
                if (changed)
                    clusterUpdates++;
            }
            if (clusterUpdates > 0)
            {
                updated += clusterUpdates;
                DebugCr(
                    $"wall-plane-unify: size={members.Count} winner={winnerIdx} maxRes={bestMaxRes:F4}");
            }
        }
        return updated;
    }

    /// <summary>
    /// Unify-Toleranz ≈ PlaneThreshold (1–3 cm). PointThreshold-Dedup (bis 5 cm) kann
    /// grössere Offsets erzeugen — die heilen wir nicht erzwingen (Fail-Closed / SV).
    /// </summary>
    private static double WallUnifyMaxResidual(in Precision precision)
        => Math.Clamp(precision.PlaneThreshold, 0.01, 0.03);

    private static int CandidateScore(SurfaceBlock b)
    {
        int score = b.HasExtrusionGroundEdge ? 1_000_000 : 0;
        score += b.TriangleIndices.Count;
        return score;
    }

    private static (Vector256<double> n, double d) EffectiveWallPlane(SolidMesh mesh, SurfaceBlock block)
    {
        if (block.HasExtrusionGroundEdge
            && WallGroundLinking.TryGetExtrusionPlane(mesh,
                block.ExtrusionGroundVertexA, block.ExtrusionGroundVertexB,
                out var extN, out double extD))
            return (extN, extD);
        return (block.Plane.Normal, block.Plane.D);
    }

    private static double MaxBlockResidualToNormalD(
        SolidMesh mesh, SurfaceBlock block, Vector256<double> n, double d)
    {
        double max = 0;
        var seen = new BitSet(mesh.VertexCount);
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseV = triangle * 3;
            for (int c = 0; c < 3; c++)
            {
                int v = mesh.TriVerts[baseV + c];
                if (v == SolidMesh.GhostVertex || !seen.Add(v))
                    continue;
                max = Math.Max(max,
                    Math.Abs(Vector256.Dot(n, mesh.GetSearchPoint(v)) - d));
            }
        }
        return max;
    }

    private static Vector256<double>[] CollectBlocksPoints(SolidMesh mesh, List<int> blockIndices)
    {
        var seen = new BitSet(mesh.VertexCount);
        var list = new List<Vector256<double>>(32);
        foreach (int bi in blockIndices)
        {
            var block = mesh.Blocks[bi];
            foreach (int triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                int baseV = triangle * 3;
                for (int c = 0; c < 3; c++)
                {
                    int v = mesh.TriVerts[baseV + c];
                    if (v == SolidMesh.GhostVertex || !seen.Add(v))
                        continue;
                    list.Add(mesh.GetSearchPoint(v));
                }
            }
        }
        return [.. list];
    }

    private static BitSet AllIndices(int count)
    {
        var indices = new BitSet();
        for (int i = 0; i < count; i++)
            indices.Add(i);
        return indices;
    }

    private static bool PlanesNearlyEqual(in Plane a, in Plane b)
    {
        double dot = a.NormalDot(b);
        if (Math.Abs(dot) < 0.9999)
            return false;
        double dDiff = dot >= 0 ? Math.Abs(a.D - b.D) : Math.Abs(a.D + b.D);
        return dDiff < 1e-9;
    }

    public static int RefitAllBlockPlanes(in Precision precision, SolidMesh mesh)
    {
        int updated = 0;
        var pointScratch = new Vector256<double>[Math.Max(8, mesh.VertexCount)];
        var seen = new BitSet(mesh.VertexCount);
        double maxAcceptable = Math.Max(precision.PlaneThreshold * 10.0, 0.05);
        var strict = new Precision(
            precision.Decimals, precision.PointThreshold, precision.PlaneThreshold,
            maxPlaneOutlierRatio: 0.0);

        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;

            Plane? best = null;
            double bestMaxRes = double.MaxValue;

            if (TryCollectBlockSearchPoints(mesh, block, seen, pointScratch, out int count)
                && count >= 3)
            {
                if (TryFitBlockPlane(in strict, block.SurfaceType,
                        pointScratch.AsSpan(0, count), block.Plane, out var fitted))
                {
                    best = fitted;
                    bestMaxRes = MaxResidual(pointScratch.AsSpan(0, count), fitted);
                }
            }

            if (bestMaxRes > maxAcceptable
                && TryCollectExteriorRingPoints(mesh, block, seen, pointScratch, out int ringCount)
                && ringCount >= 3)
            {
                if (TryFitBlockPlane(in strict, block.SurfaceType,
                        pointScratch.AsSpan(0, ringCount), block.Plane, out var ringFitted))
                {
                    double ringMax = MaxResidual(pointScratch.AsSpan(0, ringCount), ringFitted);
                    if (ringMax < bestMaxRes)
                    {
                        best = ringFitted;
                        bestMaxRes = ringMax;
                    }
                }
            }

            if (best is null
                && TryCollectBlockSearchPoints(mesh, block, seen, pointScratch, out int fallbackCount)
                && fallbackCount >= 3
                && TryFitBlockPlane(in precision, block.SurfaceType,
                    pointScratch.AsSpan(0, fallbackCount), block.Plane, out var looseFitted))
            {
                best = looseFitted;
            }

            if (best is not { } plane)
                continue;

            block.Plane = plane;
            updated++;
        }
        return updated;
    }

    /// <summary>
    /// Ausnahme: Wall mit max. Residuum ≥ <see cref="WallSplitMinResidualMeters"/> und ≥2
    /// koplanaren Vertikal-Dreiecksgruppen → je Gruppe ein SurfaceBlock (gleicher SourceSurfaceIndex).
    /// </summary>
    public static int SplitNonPlanarWallsException(
        in Precision precision, SolidMesh mesh, HealingLog? log)
    {
        double splitThr = Math.Max(WallSplitMinResidualMeters, precision.PlaneThreshold * 8.0);
        double coplanarDot = 0.99;
        double coplanarD = Math.Max(precision.PlaneThreshold * 4.0, 0.04);
        int splitEvents = 0;

        int originalBlockCount = mesh.Blocks.Count;
        for (int bi = 0; bi < originalBlockCount; bi++)
        {
            var block = mesh.Blocks[bi];
            if (block.SurfaceType != SurfaceType.Wall || block.TriangleIndices.Count == 0)
                continue;
            // Bereits als Ausnahme-Split markiert: nicht erneut zerlegen.
            if (block.WallPlaneSplitException)
                continue;

            var realTris = new List<int>();
            foreach (int t in block.TriangleIndices)
            {
                if (!mesh.IsGhostTriangle(t))
                    realTris.Add(t);
            }
            if (realTris.Count < 2)
                continue;

            double maxRes = MaxBlockVertexResidual(mesh, block);
            if (maxRes < splitThr)
                continue; // Normalfall: keine Ausnahme

            var triPlane = new (Vector256<double> n, double d, bool ok)[realTris.Count];
            for (int i = 0; i < realTris.Count; i++)
                triPlane[i] = TryTriangleVerticalPlane(mesh, realTris[i]);

            var parent = new int[realTris.Count];
            for (int i = 0; i < parent.Length; i++)
                parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }

            void Union(int a, int b)
            {
                a = Find(a);
                b = Find(b);
                if (a != b)
                    parent[b] = a;
            }

            for (int i = 0; i < realTris.Count; i++)
            {
                if (!triPlane[i].ok)
                    continue;
                for (int j = i + 1; j < realTris.Count; j++)
                {
                    if (!triPlane[j].ok)
                        continue;
                    double signedDot = Vector256.Dot(triPlane[i].n, triPlane[j].n);
                    if (Math.Abs(signedDot) < coplanarDot)
                        continue;
                    double dd = signedDot >= 0
                        ? Math.Abs(triPlane[i].d - triPlane[j].d)
                        : Math.Abs(triPlane[i].d + triPlane[j].d);
                    if (dd > coplanarD)
                        continue;
                    Union(i, j);
                }
            }

            var groups = new Dictionary<int, List<int>>();
            for (int i = 0; i < realTris.Count; i++)
            {
                int r = Find(i);
                if (!groups.TryGetValue(r, out var list))
                    groups[r] = list = [];
                list.Add(realTris[i]);
            }
            if (groups.Count <= 1)
                continue;

            var ordered = groups.Values.OrderByDescending(static g => g.Count).ToList();
            // Sicherheitsnetz: zu viele Patches → Ausnahme abbrechen (kein Split).
            if (ordered.Count > 8)
                continue;

            int patchesCreated = 0;
            for (int g = 1; g < ordered.Count; g++)
            {
                var patchTris = ordered[g];
                var patch = new SurfaceBlock
                {
                    Index = mesh.Blocks.Count,
                    SourceSurfaceIndex = block.SourceSurfaceIndex,
                    OriginBuildingPartIndex = block.OriginBuildingPartIndex,
                    SurfaceType = block.SurfaceType,
                    Start = patchTris.Min(),
                    Plane = block.Plane,
                    ComponentId = block.ComponentId,
                    ReclassifiedFromRoof = block.ReclassifiedFromRoof,
                    FullyStitched = block.FullyStitched,
                    WallPlaneSplitException = true,
                    WallPlaneSplitMaxResidual = maxRes,
                };
                foreach (var item in block.OriginalPointOfVertex)
                    patch.OriginalPointOfVertex.Add(item.Key, item.Value);
                patch.PlaneFitGroups.AddRange(block.PlaneFitGroups);
                mesh.Blocks.Add(patch);

                var movedGhosts = new BitSet(mesh.TriangleCount);
                foreach (int triangle in patchTris)
                {
                    int baseEdge = triangle * 3;
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int neighbor = SolidMesh.TriangleOf(mesh.Twin(baseEdge + corner));
                        if (mesh.IsGhostTriangle(neighbor))
                            movedGhosts.Set(neighbor);
                    }
                    mesh.ReassignTriangleSurface(triangle, patch.Index);
                }
                foreach (int ghost in movedGhosts)
                    mesh.ReassignTriangleSurface(ghost, patch.Index);

                patch.Count = patch.TriangleIndices.Count;
                if (!TryRebuildBoundaryRings(mesh, patch))
                {
                    // Ring-Rebuild fehlgeschlagen: Patch bleibt, Export kann weiter versuchen;
                    // leere Ringe sind ehrlicher als kaputte Starthalbkanten.
                    patch.BoundaryRingStarts.Clear();
                    patch.ExteriorBoundaryRingStarts.Clear();
                    patch.InteriorBoundaryRingStarts.Clear();
                }
                patchesCreated++;
            }

            block.WallPlaneSplitException = true;
            block.WallPlaneSplitMaxResidual = maxRes;
            block.Count = block.TriangleIndices.Count;
            // Alte Ringstarts sind ungültig (Dreiecke umgehängt).
            if (!TryRebuildBoundaryRings(mesh, block))
            {
                block.BoundaryRingStarts.Clear();
                block.ExteriorBoundaryRingStarts.Clear();
                block.InteriorBoundaryRingStarts.Clear();
            }

            int totalPatches = patchesCreated + 1;
            log?.WallPlaneSplits.Add(
                (block.SourceSurfaceIndex, totalPatches, maxRes));
            splitEvents++;
            DebugCr(
                $"wall-plane-split exception: source={block.SourceSurfaceIndex} patches={totalPatches} maxRes={maxRes:F4}");
        }
        return splitEvents;
    }

    private static void DebugCr(string message)
    {
        if (Environment.GetEnvironmentVariable("CR_DEBUG") == "1")
            Console.WriteLine("  [CR] " + message);
    }

    private static double MaxBlockVertexResidual(SolidMesh mesh, SurfaceBlock block)
    {
        double maxRes = 0;
        var seen = new BitSet(mesh.VertexCount);
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseV = triangle * 3;
            for (int c = 0; c < 3; c++)
            {
                int v = mesh.TriVerts[baseV + c];
                if (v == SolidMesh.GhostVertex || !seen.Add(v))
                    continue;
                maxRes = Math.Max(maxRes,
                    Math.Abs(block.Plane.DistanceToPoint(mesh.GetSearchPoint(v))));
            }
        }
        return maxRes;
    }

    /// <summary>
    /// Baut BoundaryRingStarts neu aus der aktuellen Real/Ghost- und Surface-Zuordnung —
    /// ohne CDT-Session (kein Session-Grid).
    /// </summary>
    private static bool TryRebuildBoundaryRings(SolidMesh mesh, SurfaceBlock block)
    {
        block.BoundaryRingStarts.Clear();
        block.ExteriorBoundaryRingStarts.Clear();
        block.InteriorBoundaryRingStarts.Clear();

        // Alle Rand-Halbkanten (Twin = Ghost oder anderer Surface-Block).
        var boundaryEdges = new List<int>();
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseE = triangle * 3;
            for (int c = 0; c < 3; c++)
            {
                int edge = baseE + c;
                int twin = mesh.Twin(edge);
                int otherTri = SolidMesh.TriangleOf(twin);
                bool foreign = mesh.IsGhostTriangle(otherTri)
                    || mesh.TriSurface[otherTri] != block.Index;
                if (foreign)
                    boundaryEdges.Add(edge);
            }
        }
        if (boundaryEdges.Count < 3)
            return false;

        // Ringe über Surface-Rand-Walk (nicht Ghost-NextBoundary — Inter-Patch ist Real–Real).
        var remaining = new HashSet<int>(boundaryEdges);
        while (remaining.Count > 0)
        {
            int start = -1;
            foreach (int e in remaining)
            {
                start = e;
                break;
            }
            if (start < 0)
                break;
            var ring = new List<int>();
            int current = start;
            int guard = boundaryEdges.Count + 4;
            bool closed = false;
            while (guard-- > 0)
            {
                if (!remaining.Remove(current))
                    break;
                ring.Add(current);
                int dest = mesh.DestVertex(current);
                int next = -1;
                foreach (int cand in remaining)
                {
                    if (mesh.OriginVertex(cand) != dest)
                        continue;
                    next = cand;
                    break;
                }
                // Auch bereits besuchte Startkante zum Schließen.
                if (next < 0 && mesh.OriginVertex(start) == dest && ring.Count >= 3)
                {
                    closed = true;
                    break;
                }
                if (next < 0)
                    break;
                current = next;
                if (current == start)
                {
                    closed = true;
                    break;
                }
            }
            if (!closed || ring.Count < 3)
                return false;
            block.ExteriorBoundaryRingStarts.Add(ring[0]);
            block.BoundaryRingStarts.Add(ring[0]);
        }
        return block.BoundaryRingStarts.Count > 0;
    }

    private static (Vector256<double> n, double d, bool ok) TryTriangleVerticalPlane(
        SolidMesh mesh, int triangle)
    {
        int baseV = triangle * 3;
        var a = mesh.GetSearchPoint(mesh.TriVerts[baseV]);
        var b = mesh.GetSearchPoint(mesh.TriVerts[baseV + 1]);
        var c = mesh.GetSearchPoint(mesh.TriVerts[baseV + 2]);
        var n = (b - a).CrossProduct(c - a);
        double nx = n[0], ny = n[1];
        double len = Math.Sqrt(nx * nx + ny * ny);
        if (len < 1e-12)
            return (default, 0, false);
        nx /= len;
        ny /= len;
        if (nx < -1e-15 || (Math.Abs(nx) <= 1e-15 && ny < 0))
        {
            nx = -nx;
            ny = -ny;
        }
        var normal = Vector256.Create(nx, ny, 0.0, 0.0);
        double d = nx * a[0] + ny * a[1];
        return (normal, d, true);
    }

    private static double MaxResidual(ReadOnlySpan<Vector256<double>> points, in Plane plane)
    {
        double max = 0;
        for (int i = 0; i < points.Length; i++)
        {
            double r = Math.Abs(plane.DistanceToPoint(points[i]));
            if (r > max)
                max = r;
        }
        return max;
    }

    private static bool TryCollectBlockSearchPoints(
        SolidMesh mesh,
        SurfaceBlock block,
        BitSet seen,
        Vector256<double>[] pointScratch,
        out int count)
    {
        count = 0;
        seen.Clear();
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseV = triangle * 3;
            for (int c = 0; c < 3; c++)
            {
                int v = mesh.TriVerts[baseV + c];
                if (v == SolidMesh.GhostVertex || !seen.Add(v))
                    continue;
                if (count >= pointScratch.Length)
                    return count >= 3;
                pointScratch[count++] = mesh.GetSearchPoint(v);
            }
        }
        return count >= 3;
    }

    private static bool TryCollectExteriorRingPoints(
        SolidMesh mesh,
        SurfaceBlock block,
        BitSet seen,
        Vector256<double>[] pointScratch,
        out int count)
    {
        count = 0;
        seen.Clear();
        foreach (int start in block.ExteriorBoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges)
                || ringEdges.Length < 3)
                continue;
            foreach (int edge in ringEdges)
            {
                int v = mesh.OriginVertex(edge);
                if (v == SolidMesh.GhostVertex || !seen.Add(v))
                    continue;
                if (count >= pointScratch.Length)
                    return count >= 3;
                pointScratch[count++] = mesh.GetSearchPoint(v);
            }
        }
        return count >= 3;
    }

    private static bool TryFitBlockPlane(
        in Precision precision,
        SurfaceType surfaceType,
        ReadOnlySpan<Vector256<double>> points,
        in Plane previous,
        out Plane fitted)
    {
        fitted = default;
        var indices = new BitSet();
        for (int i = 0; i < points.Length; i++)
            indices.Add(i);

        bool ok = surfaceType switch
        {
            SurfaceType.Ground => PlaneFit.TryHorizontal(
                in precision, points, indices, out fitted),
            SurfaceType.Wall => TryFitWall(in precision, points, indices, out fitted),
            _ => PlaneFit.TryGeneral(in precision, points, indices, out fitted),
        };
        if (!ok)
            return false;

        if (previous.Normal != default && fitted.NormalDot(previous) < 0)
            fitted = fitted.Flipped();
        return true;
    }

    private static bool TryFitWall(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        BitSet indices,
        out Plane fitted)
    {
        if (PlaneFit.TryVertical(in precision, points, indices, out fitted))
            return true;

        var forceVertical = new Precision(
            precision.Decimals, precision.PointThreshold, planeThreshold: 1e6,
            maxPlaneOutlierRatio: 0.0);
        if (PlaneFit.TryVertical(in forceVertical, points, indices, out fitted))
            return true;

        if (PlaneFit.TryGeneral(in precision, points, indices, out fitted))
            return true;

        fitted = default;
        return false;
    }
}

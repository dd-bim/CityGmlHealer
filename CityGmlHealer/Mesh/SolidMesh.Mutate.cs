using CityGmlGeometry;

using CityGmlHealer.Grid;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Transaktional vorvalidierbare Topologie-Mutationen fuer den Randabgleich im HoleClosing.
/// </summary>
public sealed partial class SolidMesh
{
    /// <summary>
    /// Vereinigt zwei virtuelle Vertex-Identitäten topologisch, ohne eine Koordinate zu verändern.
    /// Jede Surface behält über <see cref="SurfaceBlock.OriginalPointOfVertex"/> weiterhin ihre
    /// eigene Originalkoordinate. Die Operation wird nur zugelassen, wenn kein Block bereits beide
    /// IDs enthält; andernfalls könnte eine Kante oder ein Dreieck kollabieren.
    /// </summary>
    internal bool TryAliasVertices(
        IReadOnlyDictionary<int, int> aliases,
        IReadOnlySet<int>? ignoredBlocks = null)
    {
        if (aliases.Count == 0)
            return true;

        int Resolve(int vertex)
        {
            int guard = aliases.Count + 1;
            while (guard-- > 0 && aliases.TryGetValue(vertex, out int canonical))
                vertex = canonical;
            return guard >= 0 ? vertex : -1;
        }

        foreach (var block in Blocks)
        {
            if (ignoredBlocks?.Contains(block.Index) == true)
                continue;
            var resolvedVertices = new HashSet<int>();
            var sourceVertices = new HashSet<int>();
            foreach (int triangle in block.TriangleIndices)
            {
                int start = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertex = _triVerts[start + corner];
                    if (vertex == GhostVertex || !sourceVertices.Add(vertex))
                        continue;
                    int resolved = Resolve(vertex);
                    if ((uint)resolved >= (uint)VertexCount || !resolvedVertices.Add(resolved))
                        return false;
                }
            }
        }

        foreach (var block in Blocks)
        {
            if (ignoredBlocks?.Contains(block.Index) == true)
                continue;
            foreach (int triangle in block.TriangleIndices)
            {
                int start = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                    if (_triVerts[start + corner] != GhostVertex)
                        _triVerts[start + corner] = Resolve(_triVerts[start + corner]);
            }

            foreach (var (vertex, original) in block.OriginalPointOfVertex.ToArray())
            {
                int resolved = Resolve(vertex);
                if (resolved == vertex)
                    continue;
                block.OriginalPointOfVertex.Remove(vertex);
                block.OriginalPointOfVertex[resolved] = original;
            }
            for (int groupIndex = 0; groupIndex < block.PlaneFitGroups.Count; groupIndex++)
            {
                var group = block.PlaneFitGroups[groupIndex];
                var vertices = group.Vertices.Select(Resolve).Distinct().ToArray();
                block.PlaneFitGroups[groupIndex] = new PlaneFitGroup(
                    group.OriginalPointIndices, vertices);
            }
        }
        return true;
    }

    /// <summary>Findet eine reale fixierte Randkante eines Blocks ohne Sitzungs-/VertexIncident-Zustand.</summary>
    internal int FindFixedBoundaryEdge(SurfaceBlock block, int a, int b)
    {
        foreach (int triangle in block.TriangleIndices)
        {
            if (IsGhostTriangle(triangle)) continue;
            int baseEdge = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int edge = baseEdge + corner;
                if (!IsFixed(edge)) continue;
                int origin = OriginVertex(edge), destination = DestVertex(edge);
                if ((origin == a && destination == b) || (origin == b && destination == a))
                    return edge;
            }
        }
        return -1;
    }

    /// <summary>
    /// Prüft einen vorhandenen globalen Vertex als echten inneren Teilpunkt einer Real↔Ghost-
    /// Randkante. Die beiden neuen realen Dreiecke müssen im Integer-Gitter strikt positiv bleiben.
    /// Diese Methode ist rein lesend und dient der Batch-Vorvalidierung im HoleClosing.
    /// </summary>
    internal bool CanSplitBoundaryEdge(in Precision precision, int edge, int vertex)
        => TryGetBoundarySplitData(in precision, edge, vertex, out _, out _, out _, out _, out _, out _);

    /// <summary>
    /// Spaltet eine validierte Randkante lokal. Aus einem Real-/Ghost-Paar entstehen zwei reale und
    /// zwei Ghost-Dreiecke; anschließend wird nur die betroffene Nachbarschaft nach-Delaunayisiert.
    /// </summary>
    internal bool TrySplitBoundaryEdge(
        in Precision precision, int edge, int vertex, out int firstHalfEdge, out int secondHalfEdge)
    {
        firstHalfEdge = secondHalfEdge = -1;
        if (!TryGetBoundarySplitData(in precision, edge, vertex,
            out var block, out var grid, out _, out _, out _, out var gv))
            return false;

        int a = OriginVertex(edge);
        var allStarts = CaptureBoundaryStarts(block.BoundaryRingStarts, edge, a, vertex);
        var exteriorStarts = CaptureBoundaryStarts(block.ExteriorBoundaryRingStarts, edge, a, vertex);
        var interiorStarts = CaptureBoundaryStarts(block.InteriorBoundaryRingStarts, edge, a, vertex);

        BeginInsertionSession(block.Index, block.Plane, grid);
        var registered = new BitSet(VertexCount);
        foreach (int triangle in block.TriangleIndices)
        {
            int baseVertex = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int current = _triVerts[baseVertex + corner];
                if (current == GhostVertex || !registered.Add(current)) continue;
                RegisterGridPoint(current, grid.ToGrid(
                    block.Plane.ProjectToLocal(GetSurfacePoint(block, current))));
            }
        }
        RegisterGridPoint(vertex, gv);

        (firstHalfEdge, secondHalfEdge) = SplitEdgeAtVertex(edge, vertex);
        RestoreBoundaryStarts(block, block.BoundaryRingStarts, allStarts);
        RestoreBoundaryStarts(block, block.ExteriorBoundaryRingStarts, exteriorStarts);
        RestoreBoundaryStarts(block, block.InteriorBoundaryRingStarts, interiorStarts);
        block.FullyStitched = false;
        return true;
    }

    private bool TryGetBoundarySplitData(
        in Precision precision,
        int edge,
        int vertex,
        out SurfaceBlock block,
        out FixedGrid grid,
        out Vector128<long> ga,
        out Vector128<long> gb,
        out Vector128<long> gc,
        out Vector128<long> gv)
    {
        block = null!;
        grid = default;
        ga = gb = gc = gv = default;
        if (edge < 0 || edge >= _triVerts.Count || vertex < 0 || vertex >= VertexCount
            || !IsFixed(edge) || IsGhostTriangle(TriangleOf(edge))
            || !IsGhostTriangle(TriangleOf(Twin(edge))))
            return false;

        int owner = _triSurface[TriangleOf(edge)];
        if (owner < 0 || owner >= Blocks.Count)
            return false;
        block = Blocks[owner];

        int a = OriginVertex(edge), b = DestVertex(edge), c = _triVerts[edge];
        if (vertex == a || vertex == b || vertex == c)
            return false;
        foreach (int triangle in block.TriangleIndices)
        {
            int baseVertex = triangle * 3;
            if (_triVerts[baseVertex] == vertex || _triVerts[baseVertex + 1] == vertex
                || _triVerts[baseVertex + 2] == vertex)
                return false;
        }

        var pa = block.Plane.ProjectToLocal(GetSurfacePoint(block, a));
        var pb = block.Plane.ProjectToLocal(GetSurfacePoint(block, b));
        var pc = block.Plane.ProjectToLocal(GetSurfacePoint(block, c));
        var pv = block.Plane.ProjectToLocal(GetSearchPoint(vertex));
        var ab = pb - pa;
        double lengthSquared = Vector128.Dot(ab, ab);
        if (!(lengthSquared > 1e-20))
            return false;
        double t = Vector128.Dot(pv - pa, ab) / lengthSquared;
        if (!(t > 1e-10 && t < 1.0 - 1e-10))
            return false;
        var difference = pv - (pa + (ab * t));
        if (Vector128.Dot(difference, difference) > precision.PointThresholdSquared)
            return false;

        var min = Vector128.Min(Vector128.Min(pa, pb), Vector128.Min(pc, pv));
        var max = Vector128.Max(Vector128.Max(pa, pb), Vector128.Max(pc, pv));
        foreach (int triangle in block.TriangleIndices)
        {
            int baseVertex = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int current = _triVerts[baseVertex + corner];
                if (current == GhostVertex) continue;
                var point = block.Plane.ProjectToLocal(GetSurfacePoint(block, current));
                min = Vector128.Min(min, point);
                max = Vector128.Max(max, point);
            }
        }
        if (!FixedGrid.TryDetermine(in precision, min, max, out grid))
            return false;
        ga = grid.ToGrid(pa); gb = grid.ToGrid(pb); gc = grid.ToGrid(pc); gv = grid.ToGrid(pv);
        return VectorExtensions.DeterminantSign(ga, gv, gc) > 0
            && VectorExtensions.DeterminantSign(gv, gb, gc) > 0;
    }

    private (int a, int b)[] CaptureBoundaryStarts(List<int> starts, int splitEdge, int a, int vertex)
    {
        var pairs = new (int a, int b)[starts.Count];
        for (int i = 0; i < starts.Count; i++)
            pairs[i] = starts[i] == splitEdge
                ? (a, vertex)
                : (OriginVertex(starts[i]), DestVertex(starts[i]));
        return pairs;
    }

    private void RestoreBoundaryStarts(SurfaceBlock block, List<int> starts, (int a, int b)[] pairs)
    {
        for (int i = 0; i < pairs.Length; i++)
        {
            int edge = FindFixedBoundaryEdge(block, pairs[i].a, pairs[i].b);
            if (edge < 0)
                throw new InvalidOperationException(
                    $"Boundary start {pairs[i].a}-{pairs[i].b} disappeared during a validated edge split.");
            starts[i] = edge;
        }
    }
}

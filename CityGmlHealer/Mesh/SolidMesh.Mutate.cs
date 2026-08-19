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
    /// eigene Originalkoordinate. Die Operation wird nur abgelehnt, wenn sie ein reales Dreieck
    /// tatsächlich kollabieren ließe (zwei seiner drei Ecken werden nach Auflösung identisch) --
    /// eine blosse Mehrfachreferenz desselben Vertex an unterschiedlichen, nicht gemeinsam in einem
    /// Dreieck liegenden Stellen EINES Blocks ist topologisch zulässig (Nutzer-Klarstellung: ein
    /// Rand ist ein Rand, ob innen oder aussen -- eine einzelne Berührung zwischen zwei
    /// Randreferenzen zerlegt die Fläche nicht in mehrere Komponenten, siehe Abschnitt "Stitching
    /// und Orientierung"). Eine kollabierende KANTE zeigt sich zwangsläufig in jedem Dreieck, das
    /// diese Kante besitzt -- die Pro-Dreieck-Prüfung deckt also auch diesen Fall ab.
    /// </summary>
    internal bool TryAliasVertices(
        IReadOnlyDictionary<VertexId, VertexId> aliases,
        IReadOnlySet<BlockId>? ignoredBlocks = null)
    {
        if (aliases.Count == 0)
            return true;

        VertexId Resolve(VertexId vertex)
        {
            int guard = aliases.Count + 1;
            while (guard-- > 0 && aliases.TryGetValue(vertex, out var canonical))
                vertex = canonical;
            return guard >= 0 ? vertex : VertexId.Ghost;
        }

        foreach (var block in Blocks)
        {
            if (ignoredBlocks?.Contains(block.Index) == true)
                continue;
            foreach (var triangle in block.TriangleIndices)
            {
                int start = triangle * 3;
                var v0 = new VertexId(_triVerts[start]);
                var v1 = new VertexId(_triVerts[start + 1]);
                var v2 = new VertexId(_triVerts[start + 2]);
                if (v0 == VertexId.Ghost || v1 == VertexId.Ghost || v2 == VertexId.Ghost)
                    continue;
                var r0 = Resolve(v0); var r1 = Resolve(v1); var r2 = Resolve(v2);
                if ((uint)r0.Value >= (uint)VertexCount || (uint)r1.Value >= (uint)VertexCount
                    || (uint)r2.Value >= (uint)VertexCount)
                    return false;
                if (r0 == r1 || r1 == r2 || r2 == r0)
                    return false; // echtes Kollabieren, keine blosse Mehrfachberuehrung
            }
        }

        foreach (var block in Blocks)
        {
            if (ignoredBlocks?.Contains(block.Index) == true)
                continue;
            foreach (var triangle in block.TriangleIndices)
            {
                int start = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                    if (_triVerts[start + corner] != GhostVertex)
                        _triVerts[start + corner] = Resolve(new VertexId(_triVerts[start + corner]));
            }

            foreach (var (vertex, original) in block.OriginalPointOfVertex.ToArray())
            {
                var resolved = Resolve(vertex);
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
    internal HalfEdgeId FindFixedBoundaryEdge(SurfaceBlock block, VertexId a, VertexId b)
    {
        foreach (var triangle in block.TriangleIndices)
        {
            if (IsGhostTriangle(triangle)) continue;
            for (int corner = 0; corner < 3; corner++)
            {
                var edge = triangle.Edge(corner);
                if (!IsFixed(edge)) continue;
                var origin = OriginVertex(edge);
                var destination = DestVertex(edge);
                if ((origin == a && destination == b) || (origin == b && destination == a))
                    return edge;
            }
        }
        return HalfEdgeId.None;
    }

    /// <summary>
    /// Prüft einen vorhandenen globalen Vertex als echten inneren Teilpunkt einer Real↔Ghost-
    /// Randkante. Die beiden neuen realen Dreiecke müssen im Integer-Gitter strikt positiv bleiben.
    /// Diese Methode ist rein lesend und dient der Batch-Vorvalidierung im HoleClosing.
    /// </summary>
    internal bool CanSplitBoundaryEdge(in Precision precision, HalfEdgeId edge, VertexId vertex)
        => TryGetBoundarySplitData(in precision, edge, vertex, out _, out _, out _, out _, out _, out _);

    /// <summary>
    /// Spaltet eine validierte Randkante lokal. Aus einem Real-/Ghost-Paar entstehen zwei reale und
    /// zwei Ghost-Dreiecke; anschließend wird nur die betroffene Nachbarschaft nach-Delaunayisiert.
    /// </summary>
    internal bool TrySplitBoundaryEdge(
        in Precision precision, HalfEdgeId edge, VertexId vertex, out HalfEdgeId firstHalfEdge, out HalfEdgeId secondHalfEdge)
    {
        firstHalfEdge = secondHalfEdge = HalfEdgeId.None;
        if (!TryGetBoundarySplitData(in precision, edge, vertex,
            out var block, out var grid, out _, out _, out _, out var gv))
            return false;

        var a = OriginVertex(edge);
        var allStarts = CaptureBoundaryStarts(block.BoundaryRingStarts, edge, a, vertex);
        var exteriorStarts = CaptureBoundaryStarts(block.ExteriorBoundaryRingStarts, edge, a, vertex);
        var interiorStarts = CaptureBoundaryStarts(block.InteriorBoundaryRingStarts, edge, a, vertex);

        BeginInsertionSession(block.Index, block.Plane, grid);
        var registered = new BitSet(VertexCount);
        foreach (var triangle in block.TriangleIndices)
        {
            for (int corner = 0; corner < 3; corner++)
            {
                var current = new VertexId(_triVerts[triangle.Edge(corner)]);
                if (current == VertexId.Ghost || !registered.Add(current)) continue;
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
        HalfEdgeId edge,
        VertexId vertex,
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
        if (edge.Value < 0 || edge.Value >= _triVerts.Count || vertex.Value < 0 || vertex.Value >= VertexCount
            || !IsFixed(edge) || IsGhostTriangle(TriangleOf(edge))
            || !IsGhostTriangle(TriangleOf(Twin(edge))))
            return false;

        var owner = new BlockId(_triSurface[TriangleOf(edge)]);
        if (owner.IsNone || owner.Value >= Blocks.Count)
            return false;
        block = Blocks[owner];

        var a = OriginVertex(edge); var b = DestVertex(edge); var c = new VertexId(_triVerts[edge]);
        if (vertex == a || vertex == b || vertex == c)
            return false;
        // Eine Mehrfachreferenz von vertex an anderer Stelle desselben Blocks (Rand beruehrt sich
        // selbst, oder ein Loch beruehrt den Aussenrand) ist topologisch zulaessig -- siehe
        // Nutzer-Klarstellung in TryAliasVertices' Doku. Die Determinanten-Pruefung unten validiert
        // bereits praezise, ob die beiden NEUEN lokalen Dreiecke (a,v,c) und (v,b,c) an dieser
        // Splitstelle gueltig sind; das ist die einzige tatsaechlich relevante Bedingung.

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
        foreach (var triangle in block.TriangleIndices)
        {
            for (int corner = 0; corner < 3; corner++)
            {
                var current = new VertexId(_triVerts[triangle.Edge(corner)]);
                if (current == VertexId.Ghost) continue;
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

    private (VertexId a, VertexId b)[] CaptureBoundaryStarts(List<HalfEdgeId> starts, HalfEdgeId splitEdge, VertexId a, VertexId vertex)
    {
        var pairs = new (VertexId a, VertexId b)[starts.Count];
        for (int i = 0; i < starts.Count; i++)
            pairs[i] = starts[i] == splitEdge
                ? (a, vertex)
                : (OriginVertex(starts[i]), DestVertex(starts[i]));
        return pairs;
    }

    private void RestoreBoundaryStarts(SurfaceBlock block, List<HalfEdgeId> starts, (VertexId a, VertexId b)[] pairs)
    {
        for (int i = 0; i < pairs.Length; i++)
        {
            var edge = FindFixedBoundaryEdge(block, pairs[i].a, pairs[i].b);
            if (edge == HalfEdgeId.None)
                throw new InvalidOperationException(
                    $"Boundary start {pairs[i].a}-{pairs[i].b} disappeared during a validated edge split.");
            starts[i] = edge;
        }
    }
}

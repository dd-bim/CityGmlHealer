using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Grid;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 4 (nach Stitching, VOR Merge): gleicht zunächst unterschiedliche kollineare Segmentierungen
/// offener Surface-Ränder durch transaktionale Neu-Triangulation der betroffenen Surfaces an. Nach
/// erneutem Stitching sind nur noch echte Lochränder übrig. Diese werden strikt je Solid-Komponente
/// zu geschlossenen Zyklen zusammengesetzt; Kanten verschiedener Solids dürfen niemals gemeinsam
/// ein Loch bilden.
///
/// Design: ein Loch wird wie eine normale Flächen-Erzeugung behandelt (siehe <see cref="SurfaceIngest"/>).
/// Der Typ und die Ebenenart werden aus den angrenzenden Surfaces abgeleitet (LOD2-Domäne):
/// <list type="bullet">
/// <item>Wall(+Ground)-Umkreis → <see cref="SurfaceType.Wall"/> + <see cref="PlaneFit.TryVertical"/>.</item>
/// <item>nur Ground → <see cref="SurfaceType.Ground"/> + <see cref="PlaneFit.TryHorizontal"/>.</item>
/// <item>nur Roof → <see cref="SurfaceType.Roof"/> + <see cref="PlaneFit.TryGeneral"/>.</item>
/// <item>unklar → <see cref="SurfaceType.None"/> + General (Merge mit jedem Nachbarn).</item>
/// </list>
/// Ear-Clipping nur für Roof/None (nicht-planar ok, TIN später erlaubt). Wall/Ground-Löcher ohne
/// passenden H/V-Fit scheitern lieber als in N General-Dreiecksebenen zu zerfallen (CR-Überlast).
///
/// Die neue Fläche muss die Randschleife GEGENÜBER der Reihenfolge der Nachbarn traversieren --
/// der eingesammelte Zyklus wird vor der Einfügung umgekehrt.
/// </summary>
public static class HoleClosing
{
    private sealed record BoundarySplitPlan(int Block, int Origin, int Destination, List<(double t, int vertex)> Vertices);
    private sealed record BoundaryReplacement(SurfaceBlock Original, SurfaceBlock Temporary);
    private sealed record HoleCycle(List<int> Vertices, List<int> OpenHalfEdges);

    /// <summary>Abgeleitete Loch-Semantik aus den angrenzenden offenen Kanten.</summary>
    private enum HoleFillKind
    {
        None,
        Wall,
        Ground,
        Roof,
    }

    internal readonly record struct BoundaryAlignmentFailure(
        string Reason, int Block = -1, int Edge = -1, int Vertex = -1);

    /// <summary>
    /// Vereinheitlicht kollineare offene Ränder, bevor sie als echte Löcher interpretiert werden.
    /// Für A-C gegenüber A-B-C wird B ausschließlich in die gröbere Kontur eingefügt. Alle Kandidaten
    /// und Ersatz-CDTs werden vor dem gemeinsamen Commit geprüft; <paramref name="changed"/> verlangt
    /// danach ein erneutes vollständiges Stitching.
    /// </summary>
    public static bool TryAlignOpenBoundaries(
        in Precision precision, SolidMesh mesh, List<int> openHalfEdges, out bool changed)
        => TryAlignOpenBoundaries(
            in precision, mesh, openHalfEdges, log: null, out changed, out _);

    internal static bool TryAlignOpenBoundaries(
        in Precision precision,
        SolidMesh mesh,
        List<int> openHalfEdges,
        HealingLog? log,
        out bool changed,
        out BoundaryAlignmentFailure failure)
    {
        changed = false;
        failure = default;
        if (openHalfEdges.Count < 2)
            return true;

        var incident = new Dictionary<int, List<(int edge, int other, int block)>>();
        foreach (int edge in openHalfEdges)
        {
            int block = mesh.TriSurface[SolidMesh.TriangleOf(edge)];
            int a = mesh.OriginVertex(edge), b = mesh.DestVertex(edge);
            AddIncident(a, edge, b, block);
            AddIncident(b, edge, a, block);
        }

        void AddIncident(int vertex, int edge, int other, int block)
        {
            if (!incident.TryGetValue(vertex, out var list))
                incident[vertex] = list = [];
            list.Add((edge, other, block));
        }

        var plans = new List<BoundarySplitPlan>();
        foreach (int edge in openHalfEdges)
        {
            int blockIndex = mesh.TriSurface[SolidMesh.TriangleOf(edge)];
            if (blockIndex < 0)
                return Fail(out failure, "boundary-without-surface", blockIndex, edge);
            int a = mesh.OriginVertex(edge), b = mesh.DestVertex(edge);
            var splits = new List<(double t, int vertex)>();

            foreach (var (vertex, vertexEdges) in incident)
            {
                if (vertex == a || vertex == b
                    || !TryParameterOnSegment(in precision, mesh, a, b, vertex, out double t))
                    continue;

                bool supportedByCollinearForeignEdge = false;
                foreach (var (_, other, otherBlock) in vertexEdges)
                {
                    if (otherBlock == blockIndex
                        || otherBlock < 0
                        || mesh.Blocks[otherBlock].ComponentId != mesh.Blocks[blockIndex].ComponentId)
                        continue;
                    if (TryParameterOnLine(in precision, mesh, a, b, other))
                    {
                        supportedByCollinearForeignEdge = true;
                        break;
                    }
                }
                if (!supportedByCollinearForeignEdge)
                    continue;
                if (!mesh.CanSplitBoundaryEdge(in precision, edge, vertex))
                    return Fail(out failure, "boundary-edge-not-splittable", blockIndex, edge, vertex);
                splits.Add((t, vertex));
            }

            if (splits.Count == 0)
                continue;
            splits.Sort(static (x, y) => x.t.CompareTo(y.t));
            for (int i = 1; i < splits.Count; i++)
                if (splits[i - 1].vertex == splits[i].vertex || splits[i - 1].t == splits[i].t)
                    return Fail(out failure, "ambiguous-boundary-split", blockIndex, edge, splits[i].vertex);
            plans.Add(new BoundarySplitPlan(blockIndex, a, b, splits));
        }

        if (plans.Count == 0)
            return true;

        // Die gesamte betroffene Surface wird aus ihrer um die neuen Randvertices erweiterten
        // Kontur constrained neu trianguliert. Mehrere nur toleranz-kollineare Punkte können eine
        // ursprünglich gerade Kante leicht knicken; sukzessive Real/Ghost-Splits würden dann von
        // der nach jedem Split veränderten lokalen CDT abhängen. Die Neu-Triangulation verarbeitet
        // dagegen alle Randconstraints gemeinsam und wird erst nach vollständigem Erfolg committed.
        int generatedVertexCount = mesh.GeneratedVertexCount;
        var replacements = new List<BoundaryReplacement>();
        var aliases = new Dictionary<int, int>();
        var planGroups = plans.GroupBy(static plan => plan.Block)
            .OrderBy(static group => group.Key)
            .Select(static group => group.ToArray())
            .ToArray();
        foreach (var blockPlans in planGroups)
        {
            NormalizePlans(blockPlans, aliases);
            var original = mesh.Blocks[blockPlans[0].Block];
            if (!TryBuildAlignedSurfaceData(
                in precision, mesh, original, blockPlans, aliases,
                out var data, out string buildFailure))
            {
                RollbackBoundaryReplacements(mesh, replacements, generatedVertexCount);
                return Fail(out failure, $"aligned-boundary-{buildFailure}", original.Index, -1);
            }

            var temporary = new SurfaceBlock
            {
                Index = mesh.Blocks.Count,
                SourceSurfaceIndex = original.SourceSurfaceIndex,
                SurfaceType = original.SurfaceType,
                Start = mesh.TriangleCount,
                Plane = original.Plane,
                ComponentId = original.ComponentId,
            };
            temporary.PlaneFitGroups.AddRange(original.PlaneFitGroups);
            mesh.Blocks.Add(temporary);
            replacements.Add(new BoundaryReplacement(original, temporary));
            if (!SurfaceIngest.TryIngestOne(
                in precision, mesh, temporary, data, out var ingestFailure))
            {
                RollbackBoundaryReplacements(mesh, replacements, generatedVertexCount);
                return Fail(out failure,
                    $"aligned-boundary-{ingestFailure.Reason}", original.Index, -1);
            }
            temporary.Count = temporary.TriangleIndices.Count;
        }

        // Eine Alias-Gruppe kann in einer weiteren Surface bereits gemeinsam vorkommen. Diese
        // Surface darf nicht blind umindiziert werden, weil dabei Dreiecke kollabieren könnten;
        // auch sie wird deshalb vor dem Commit aus ihren kanonisierten Ringen neu trianguliert.
        int originalBlockCount = mesh.Blocks.Count - replacements.Count;
        var replacedBlockIndices = replacements
            .Select(static replacement => replacement.Original.Index)
            .ToHashSet();
        for (int blockIndex = 0; blockIndex < originalBlockCount; blockIndex++)
        {
            if (replacedBlockIndices.Contains(blockIndex)
                || !BlockHasAliasCollision(mesh, mesh.Blocks[blockIndex], aliases))
                continue;
            var original = mesh.Blocks[blockIndex];
            if (!TryBuildAliasedSurfaceData(
                mesh, original, aliases, out var data, out bool collapsedEntirely))
            {
                RollbackBoundaryReplacements(mesh, replacements, generatedVertexCount);
                return Fail(out failure, "aliased-boundary-build-failed", blockIndex, -1);
            }
            var temporary = new SurfaceBlock
            {
                Index = mesh.Blocks.Count,
                SourceSurfaceIndex = original.SourceSurfaceIndex,
                SurfaceType = original.SurfaceType,
                Start = mesh.TriangleCount,
                Plane = original.Plane,
                ComponentId = original.ComponentId,
            };
            temporary.PlaneFitGroups.AddRange(original.PlaneFitGroups);
            mesh.Blocks.Add(temporary);
            replacements.Add(new BoundaryReplacement(original, temporary));
            replacedBlockIndices.Add(blockIndex);
            if (!collapsedEntirely
                && !SurfaceIngest.TryIngestOne(in precision, mesh, temporary, data))
            {
                RollbackBoundaryReplacements(mesh, replacements, generatedVertexCount);
                return Fail(out failure, "aliased-boundary-triangulation-failed", blockIndex, -1);
            }
            temporary.Count = temporary.TriangleIndices.Count;
        }

        foreach (var replacement in replacements)
            NormalizeFitGroups(replacement.Temporary, aliases);
        if (!mesh.TryAliasVertices(aliases, replacedBlockIndices))
        {
            RollbackBoundaryReplacements(mesh, replacements, generatedVertexCount);
            return Fail(out failure, "unsafe-inserted-vertex-alias", -1, -1);
        }
        foreach (var replacement in replacements)
            CommitBoundaryReplacement(mesh, replacement);
        for (int index = replacements.Count - 1; index >= 0; index--)
            mesh.Blocks.RemoveAt(replacements[index].Temporary.Index);

        if (log is not null)
            foreach (var plan in plans)
                log.BoundaryVerticesInserted += plan.Vertices.Count;
        changed = true;
        return true;

        static void NormalizePlans(BoundarySplitPlan[] group, Dictionary<int, int> aliases)
        {
            for (int planIndex = 0; planIndex < group.Length; planIndex++)
            {
                var plan = group[planIndex];
                for (int vertexIndex = 0; vertexIndex < plan.Vertices.Count; vertexIndex++)
                {
                    var item = plan.Vertices[vertexIndex];
                    plan.Vertices[vertexIndex] = (item.t, ResolveAlias(item.vertex, aliases));
                }
            }
        }
    }

    private static int ResolveAlias(int vertex, IReadOnlyDictionary<int, int> aliases)
    {
        while (aliases.TryGetValue(vertex, out int canonical))
            vertex = canonical;
        return vertex;
    }

    /// <summary>
    /// Erkennt, ob eine Alias-Auflösung in diesem Block ein reales Dreieck tatsächlich kollabieren
    /// ließe (zwei seiner drei Ecken werden nach Auflösung identisch) -- dieselbe Semantik wie
    /// <see cref="SolidMesh.TryAliasVertices"/>. Eine blosse Mehrfachreferenz desselben aufgelösten
    /// Vertex an unterschiedlichen, nicht gemeinsam in einem Dreieck liegenden Stellen ist
    /// topologisch zulässig und erfordert keinen Rebuild.
    /// </summary>
    private static bool BlockHasAliasCollision(
        SolidMesh mesh, SurfaceBlock block, IReadOnlyDictionary<int, int> aliases)
    {
        foreach (int triangle in block.TriangleIndices)
        {
            int start = triangle * 3;
            int v0 = mesh.TriVerts[start], v1 = mesh.TriVerts[start + 1], v2 = mesh.TriVerts[start + 2];
            if (v0 == SolidMesh.GhostVertex || v1 == SolidMesh.GhostVertex || v2 == SolidMesh.GhostVertex)
                continue;
            int r0 = ResolveAlias(v0, aliases), r1 = ResolveAlias(v1, aliases), r2 = ResolveAlias(v2, aliases);
            if (r0 == r1 || r1 == r2 || r2 == r0)
                return true;
        }
        return false;
    }

    private static bool TryBuildAliasedSurfaceData(
        SolidMesh mesh,
        SurfaceBlock block,
        IReadOnlyDictionary<int, int> aliases,
        out SurfaceRingData data,
        out bool collapsedEntirely)
    {
        data = null!;
        collapsedEntirely = false;
        var polygons = new List<SurfacePolygonData>(block.BoundaryRingStarts.Count);
        foreach (int start in block.BoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var edges))
                return false;
            var vertices = new List<int>(edges.Length);
            var originals = new List<int>(edges.Length);
            foreach (int edge in edges)
            {
                int source = mesh.OriginVertex(edge);
                int vertex = ResolveAlias(source, aliases);
                if (vertices.Count > 0 && vertices[^1] == vertex)
                    continue;
                vertices.Add(vertex);
                originals.Add(vertex == source ? mesh.GetOriginalPointIndex(block, source) : -1);
            }
            if (vertices.Count > 1 && vertices[0] == vertices[^1])
            {
                vertices.RemoveAt(vertices.Count - 1);
                originals.RemoveAt(originals.Count - 1);
            }
            if (vertices.Count < 3)
                continue;
            polygons.Add(new SurfacePolygonData(
                new VertexRing([.. vertices], [.. originals]), []));
        }
        if (polygons.Count == 0)
        {
            collapsedEntirely = true;
            data = new SurfaceRingData(block.Plane, [], block.SurfaceType);
            return true;
        }
        data = new SurfaceRingData(block.Plane, [.. polygons], block.SurfaceType);
        return true;
    }

    private static void NormalizeFitGroups(
        SurfaceBlock block, IReadOnlyDictionary<int, int> aliases)
    {
        for (int groupIndex = 0; groupIndex < block.PlaneFitGroups.Count; groupIndex++)
        {
            var group = block.PlaneFitGroups[groupIndex];
            var vertices = group.Vertices
                .Select(vertex => ResolveAlias(vertex, aliases))
                .Distinct()
                .ToArray();
            block.PlaneFitGroups[groupIndex] = new PlaneFitGroup(
                group.OriginalPointIndices, vertices);
        }
    }

    private static bool TryBuildAlignedSurfaceData(
        in Precision precision,
        SolidMesh mesh,
        SurfaceBlock block,
        BoundarySplitPlan[] plans,
        Dictionary<int, int> aliases,
        out SurfaceRingData data,
        out string failure)
    {
        data = null!;
        failure = string.Empty;
        var byEdge = new Dictionary<(int a, int b), BoundarySplitPlan>(plans.Length);
        foreach (var plan in plans)
        {
            var key = plan.Origin < plan.Destination
                ? (plan.Origin, plan.Destination)
                : (plan.Destination, plan.Origin);
            if (!byEdge.TryAdd(key, plan))
            {
                failure = "duplicate-split-plan";
                return false;
            }
        }

        var rings = new List<(List<int> Vertices, List<int> Originals)>(
            block.BoundaryRingStarts.Count);
        var inserted = new BitSet(mesh.VertexCount);
        foreach (var plan in plans)
            foreach (var (_, vertex) in plan.Vertices)
                inserted.Set(vertex);
        int consumedPlans = 0;
        foreach (int start in block.BoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var edges))
            {
                failure = "fixed-ring-invalid";
                return false;
            }
            var vertices = new List<int>(edges.Length + plans.Sum(static p => p.Vertices.Count));
            var originals = new List<int>(vertices.Capacity);
            foreach (int edge in edges)
            {
                int origin = mesh.OriginVertex(edge);
                int destination = mesh.DestVertex(edge);
                Add(origin, mesh.GetOriginalPointIndex(block, origin));
                var key = origin < destination ? (origin, destination) : (destination, origin);
                if (!byEdge.TryGetValue(key, out var plan))
                    continue;

                consumedPlans++;
                if (plan.Origin == origin)
                {
                    foreach (var (_, vertex) in plan.Vertices)
                        Add(vertex, mesh.GetOriginalPointIndex(block, vertex));
                }
                else
                {
                    for (int i = plan.Vertices.Count - 1; i >= 0; i--)
                    {
                        int vertex = plan.Vertices[i].vertex;
                        Add(vertex, mesh.GetOriginalPointIndex(block, vertex));
                    }
                }
            }
            if (vertices.Count < 3)
            {
                failure = "ring-too-small";
                return false;
            }
            rings.Add((vertices, originals));

            void Add(int vertex, int original)
            {
                vertices.Add(vertex);
                originals.Add(original);
            }
        }
        if (consumedPlans != plans.Length || rings.Count == 0)
        {
            failure = "split-plan-not-consumed";
            return false;
        }
        foreach (var ring in rings)
        {
            for (int index = 0; index < ring.Vertices.Count; index++)
            {
                int resolved = ResolveAlias(ring.Vertices[index], aliases);
                if (resolved == ring.Vertices[index])
                    continue;
                ring.Vertices[index] = resolved;
                ring.Originals[index] = -1;
            }
            for (int index = ring.Vertices.Count - 1; index > 0; index--)
                if (ring.Vertices[index] == ring.Vertices[index - 1])
                {
                    ring.Vertices.RemoveAt(index);
                    ring.Originals.RemoveAt(index);
                }
        }
        if (!CanonicalizeProjectedGridCollisions(
            in precision, mesh, block, rings, inserted, aliases, out failure))
            return false;

        var polygons = new SurfacePolygonData[rings.Count];
        for (int index = 0; index < rings.Count; index++)
        {
            var ring = rings[index];
            if (ring.Vertices.Count < 3)
            {
                failure = "canonical-ring-too-small";
                return false;
            }
            polygons[index] = new SurfacePolygonData(
                new VertexRing([.. ring.Vertices], [.. ring.Originals]), []);
        }
        data = new SurfaceRingData(block.Plane, [.. polygons], block.SurfaceType);
        return true;
    }

    /// <summary>
    /// Ein auf die grobe Surface projizierter Fremdvertex kann auf demselben Decimals-Rasterpunkt
    /// wie ein vorhandener Randvertex landen, obwohl ihre ursprünglichen 3D-Koordinaten wegen des
    /// Ebenenfehlers nicht global dedupliziert wurden. Innerhalb dieser Surface sind beide Positionen
    /// identisch. Die fremde ID gewinnt, weil genau sie die Topologie mit der Nachbar-Surface teilt;
    /// die Originalpunkte selbst werden weder ersetzt noch gemittelt.
    /// </summary>
    private static bool CanonicalizeProjectedGridCollisions(
        in Precision precision,
        SolidMesh mesh,
        SurfaceBlock block,
        List<(List<int> Vertices, List<int> Originals)> rings,
        BitSet inserted,
        Dictionary<int, int> aliases,
        out string failure)
    {
        failure = string.Empty;
        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        foreach (var ring in rings)
            foreach (int vertex in ring.Vertices)
            {
                var point = block.Plane.ProjectToLocal(mesh.GetSurfacePoint(block, vertex));
                min = Vector128.Min(min, point);
                max = Vector128.Max(max, point);
            }
        if (!FixedGrid.TryDetermine(in precision, min, max, out var grid))
        {
            failure = "grid-unavailable";
            return false;
        }

        var vertexAtGridPoint = new Dictionary<(long X, long Y), int>();
        var replacement = new Dictionary<int, int>();
        foreach (var ring in rings)
            foreach (int vertex in ring.Vertices)
            {
                var point = block.Plane.ProjectToLocal(mesh.GetSurfacePoint(block, vertex));
                var gp = grid.ToGrid(point);
                var key = (gp[0], gp[1]);
                if (!vertexAtGridPoint.TryGetValue(key, out int existing))
                {
                    vertexAtGridPoint.Add(key, vertex);
                    continue;
                }
                if (existing == vertex)
                    continue;

                bool existingInserted = inserted.Contains(existing);
                bool currentInserted = inserted.Contains(vertex);
                if (!existingInserted && !currentInserted)
                {
                    failure = "existing-grid-coordinate-collision";
                    return false;
                }
                if (existingInserted && currentInserted)
                {
                    int canonical = Math.Min(existing, vertex);
                    int discarded = Math.Max(existing, vertex);
                    aliases[discarded] = canonical;
                    replacement[discarded] = canonical;
                    vertexAtGridPoint[key] = canonical;
                    continue;
                }
                if (currentInserted)
                {
                    replacement[existing] = vertex;
                    vertexAtGridPoint[key] = vertex;
                }
                else
                    replacement[vertex] = existing;
            }

        foreach (var ring in rings)
        {
            for (int index = 0; index < ring.Vertices.Count; index++)
            {
                int vertex = ring.Vertices[index];
                if (replacement.TryGetValue(vertex, out int canonical))
                {
                    ring.Vertices[index] = canonical;
                    ring.Originals[index] = mesh.GetOriginalPointIndex(block, canonical);
                }
            }
            for (int index = ring.Vertices.Count - 1; index > 0; index--)
                if (ring.Vertices[index] == ring.Vertices[index - 1])
                {
                    ring.Vertices.RemoveAt(index);
                    ring.Originals.RemoveAt(index);
                }
            if (ring.Vertices.Count > 1 && ring.Vertices[0] == ring.Vertices[^1])
            {
                ring.Vertices.RemoveAt(ring.Vertices.Count - 1);
                ring.Originals.RemoveAt(ring.Originals.Count - 1);
            }
        }
        return true;
    }

    private static void CommitBoundaryReplacement(SolidMesh mesh, BoundaryReplacement replacement)
    {
        var original = replacement.Original;
        var temporary = replacement.Temporary;
        foreach (int triangle in original.TriangleIndices.ToArray())
            mesh.DeleteTriangle(triangle);

        original.BoundaryRingStarts.Clear();
        original.ExteriorBoundaryRingStarts.Clear();
        original.InteriorBoundaryRingStarts.Clear();
        original.OriginalPointOfVertex.Clear();
        foreach (int triangle in temporary.TriangleIndices.ToArray())
            mesh.ReassignTriangleSurface(triangle, original.Index);
        original.BoundaryRingStarts.AddRange(temporary.BoundaryRingStarts);
        original.ExteriorBoundaryRingStarts.AddRange(temporary.ExteriorBoundaryRingStarts);
        original.InteriorBoundaryRingStarts.AddRange(temporary.InteriorBoundaryRingStarts);
        foreach (var item in temporary.OriginalPointOfVertex)
            original.OriginalPointOfVertex.Add(item.Key, item.Value);
        original.Start = temporary.Start;
        original.Count = original.TriangleIndices.Count;
        original.FullyStitched = false;
    }

    private static void RollbackBoundaryReplacements(
        SolidMesh mesh, List<BoundaryReplacement> replacements, int generatedVertexCount)
    {
        for (int index = replacements.Count - 1; index >= 0; index--)
        {
            var temporary = replacements[index].Temporary;
            foreach (int triangle in temporary.TriangleIndices.ToArray())
                mesh.DeleteTriangle(triangle);
            mesh.Blocks.RemoveAt(temporary.Index);
        }
        mesh.TruncateGeneratedVertices(generatedVertexCount);
    }

    private static bool Fail(
        out BoundaryAlignmentFailure failure,
        string reason,
        int block,
        int edge,
        int vertex = -1)
    {
        failure = new BoundaryAlignmentFailure(reason, block, edge, vertex);
        return false;
    }


    private static bool TryParameterOnSegment(
        in Precision precision, SolidMesh mesh, int a, int b, int vertex, out double t)
    {
        var pa = mesh.GetSearchPoint(a);
        var direction = mesh.GetSearchPoint(b) - pa;
        double lengthSquared = Vector256.Dot(direction, direction);
        if (!(lengthSquared > 1e-20))
        {
            t = 0;
            return false;
        }
        var offset = mesh.GetSearchPoint(vertex) - pa;
        t = Vector256.Dot(offset, direction) / lengthSquared;
        if (!(t > 1e-10 && t < 1.0 - 1e-10))
            return false;
        var difference = offset - (direction * t);
        return Vector256.Dot(difference, difference) <= precision.PointThresholdSquared;
    }

    private static bool TryParameterOnLine(
        in Precision precision, SolidMesh mesh, int a, int b, int vertex)
    {
        var pa = mesh.GetSearchPoint(a);
        var direction = mesh.GetSearchPoint(b) - pa;
        double lengthSquared = Vector256.Dot(direction, direction);
        if (!(lengthSquared > 1e-20))
            return false;
        var offset = mesh.GetSearchPoint(vertex) - pa;
        var difference = offset - (direction * (Vector256.Dot(offset, direction) / lengthSquared));
        return Vector256.Dot(difference, difference) <= precision.PointThresholdSquared;
    }

    public static bool TryCloseRemainingHoles(
        in Precision precision, SolidMesh mesh, List<int> openHalfEdges, HealingLog? log = null)
    {
        if (openHalfEdges.Count == 0)
            return true;

        int initialBlockCount = mesh.Blocks.Count;

        var byComponent = new Dictionary<int, List<int>>();
        foreach (int edge in openHalfEdges)
        {
            int blockIndex = mesh.TriSurface[SolidMesh.TriangleOf(edge)];
            if (blockIndex < 0)
                return false;
            int component = mesh.Blocks[blockIndex].ComponentId;
            if (component < 0) return false;
            if (!byComponent.TryGetValue(component, out var edges))
                byComponent[component] = edges = [];
            edges.Add(edge);
        }

        foreach (var (component, edges) in byComponent)
        {
            var cycles = GroupIntoCycles(mesh, edges);
            if (cycles.Count == 0)
            {
                RollbackNewBlocks(mesh, initialBlockCount);
                return false;
            }
            foreach (var cycle in cycles)
                if (!TryFillHole(in precision, mesh, cycle, component, log))
                {
                    RollbackNewBlocks(mesh, initialBlockCount);
                    return false;
                }
        }

        return true;
    }

    /// <summary>
    /// Gruppiert offene Randkanten zu geschlossenen Zyklen: von <c>Dest(edge)</c> aus wird die
    /// nächste offene Kante mit demselben Ursprung gesucht (Vertex-Kettung, solid-weit über alle
    /// beteiligten Flächen hinweg -- ein Loch kann von mehreren Nachbarflächen gemeinsam umrandet
    /// sein). Liefert je Zyklus Vertices und die beteiligten offenen Halbkanten (für Typinferenz).
    /// </summary>
    private static List<HoleCycle> GroupIntoCycles(SolidMesh mesh, List<int> openHalfEdges)
    {
        var byOrigin = new Dictionary<int, List<int>>();
        foreach (int he in openHalfEdges)
        {
            int origin = mesh.OriginVertex(he);
            if (!byOrigin.TryGetValue(origin, out var list))
                byOrigin[origin] = list = [];
            list.Add(he);
        }

        var consumed = new HashSet<int>();
        var cycles = new List<HoleCycle>();

        foreach (int start in openHalfEdges)
        {
            if (!consumed.Add(start))
                continue;

            var vertices = new List<int> { mesh.OriginVertex(start) };
            var cycleEdges = new List<int> { start };
            int current = start;
            int guard = openHalfEdges.Count + 16;
            bool closed = false;
            while (guard-- > 0)
            {
                int dest = mesh.DestVertex(current);
                if (dest == vertices[0])
                {
                    closed = true;
                    break;
                }

                vertices.Add(dest);

                if (!byOrigin.TryGetValue(dest, out var candidates))
                    return []; // sollte bei einer echten Loch-Randschleife nie passieren

                // An einer Verzweigung: Fortsetzung mit groesstem Skalarprodukt (wenigste Abbiegung).
                var incomingDirRaw = mesh.GetSearchPoint(dest) - mesh.GetSearchPoint(mesh.OriginVertex(current));
                double incomingLen = Math.Sqrt(Vector256.Sum(incomingDirRaw * incomingDirRaw));
                var incomingDir = incomingLen > 1e-12 ? incomingDirRaw / Vector256.Create(incomingLen) : incomingDirRaw;
                int next = -1;
                double bestDot = double.NegativeInfinity;
                foreach (int candidate in candidates)
                {
                    if (consumed.Contains(candidate)) continue;
                    var candidateDirRaw = mesh.GetSearchPoint(mesh.DestVertex(candidate)) - mesh.GetSearchPoint(dest);
                    double candidateLen = Math.Sqrt(Vector256.Sum(candidateDirRaw * candidateDirRaw));
                    var candidateDir = candidateLen > 1e-12 ? candidateDirRaw / Vector256.Create(candidateLen) : candidateDirRaw;
                    double dot = Vector256.Dot(incomingDir, candidateDir);
                    if (next < 0 || dot > bestDot)
                    {
                        bestDot = dot;
                        next = candidate;
                    }
                }
                if (next < 0)
                    return [];

                consumed.Add(next);
                cycleEdges.Add(next);
                current = next;
            }

            if (!closed)
                return [];
            cycles.Add(new HoleCycle(vertices, cycleEdges));
        }

        return consumed.Count == openHalfEdges.Count ? cycles : [];
    }

    /// <summary>
    /// Domänen-Typ aus den SurfaceTypes der den Zyklus umrandenden offenen Kanten.
    /// Wall+Ground (fehlende Fassade) → Wall; reines Dachloch → Roof; unklar → None.
    /// </summary>
    private static HoleFillKind InferFillKind(SolidMesh mesh, List<int> openHalfEdges)
    {
        int wall = 0, ground = 0, roof = 0;
        foreach (int he in openHalfEdges)
        {
            int blockIndex = mesh.TriSurface[SolidMesh.TriangleOf(he)];
            if ((uint)blockIndex >= (uint)mesh.Blocks.Count)
                continue;
            switch (mesh.Blocks[blockIndex].SurfaceType)
            {
                case SurfaceType.Wall: wall++; break;
                case SurfaceType.Ground: ground++; break;
                case SurfaceType.Roof: roof++; break;
            }
        }

        // Typische LOD2-Fassadenlücke: Wall und/oder Ground, kein Roof.
        if (wall > 0 && roof == 0)
            return HoleFillKind.Wall;
        if (ground > 0 && wall == 0 && roof == 0)
            return HoleFillKind.Ground;
        if (roof > 0 && wall == 0)
            return HoleFillKind.Roof;
        // Gemischt Wall+Roof (Traufe/Giebel): Wall-Mehrheit → vertikale Patch-Priorität.
        if (wall > roof)
            return HoleFillKind.Wall;
        if (roof > 0)
            return HoleFillKind.Roof;
        return HoleFillKind.None;
    }

    /// <summary>
    /// Fit nach <see cref="HoleFillKind"/>; Ear-Clip nur wenn hier false und Kind Roof/None.
    /// </summary>
    private static bool TryFitHolePlane(
        in Precision precision,
        Vector256<double>[] points3d,
        BitSet localIndices,
        HoleFillKind kind,
        out Plane plane,
        out SurfaceType surfaceType)
    {
        plane = default;
        surfaceType = SurfaceType.None;
        return kind switch
        {
            HoleFillKind.Wall => TryFitWallHole(in precision, points3d, localIndices, out plane, out surfaceType),
            HoleFillKind.Ground => TryFitGroundHole(in precision, points3d, localIndices, out plane, out surfaceType),
            HoleFillKind.Roof => PlaneFit.TryGeneral(
                in precision, points3d.AsSpan(), localIndices, out plane, new BitSet())
                && (surfaceType = SurfaceType.Roof) == SurfaceType.Roof,
            _ => PlaneFit.TryGeneral(
                in precision, points3d.AsSpan(), localIndices, out plane, new BitSet())
                && (surfaceType = SurfaceType.None) == SurfaceType.None,
        };
    }

    private static bool TryFitWallHole(
        in Precision precision,
        Vector256<double>[] points3d,
        BitSet localIndices,
        out Plane plane,
        out SurfaceType surfaceType)
    {
        surfaceType = SurfaceType.None;
        if (PlaneFit.TryVertical(in precision, points3d.AsSpan(), localIndices, out plane))
        {
            surfaceType = SurfaceType.Wall;
            return true;
        }

        // Planar, aber nicht vertikal: lieber None+General (Merge kann in Wall ziehen) als
        // Ear-Clip-Splitter. Kein Wall-Label ohne Vertical-Fit (CR/Extrusion).
        if (PlaneFit.TryGeneral(in precision, points3d.AsSpan(), localIndices, out plane, new BitSet()))
        {
            surfaceType = SurfaceType.None;
            return true;
        }

        plane = default;
        return false;
    }

    private static bool TryFitGroundHole(
        in Precision precision,
        Vector256<double>[] points3d,
        BitSet localIndices,
        out Plane plane,
        out SurfaceType surfaceType)
    {
        surfaceType = SurfaceType.None;
        if (PlaneFit.TryHorizontal(in precision, points3d.AsSpan(), localIndices, out plane))
        {
            surfaceType = SurfaceType.Ground;
            return true;
        }

        if (PlaneFit.TryGeneral(in precision, points3d.AsSpan(), localIndices, out plane, new BitSet()))
        {
            surfaceType = SurfaceType.None;
            return true;
        }

        plane = default;
        return false;
    }

    /// <summary>
    /// Versucht domänen-passenden Ebenen-Fit; Ear-Clip nur für Roof/None-Löcher.
    /// </summary>
    private static bool TryFillHole(
        in Precision precision, SolidMesh mesh, HoleCycle cycle, int componentId, HealingLog? log)
    {
        var vertices = cycle.Vertices;
        if (vertices.Count < 3)
            return false;

        HoleFillKind kind = InferFillKind(mesh, cycle.OpenHalfEdges);

        // Traversierungsrichtung umkehren -- siehe Typ-Doku.
        vertices.Reverse();

        var points3d = new Vector256<double>[vertices.Count];
        for (int i = 0; i < vertices.Count; i++)
            points3d[i] = mesh.GetSearchPoint(vertices[i]);

        var localIndices = new BitSet();
        for (int i = 0; i < vertices.Count; i++) localIndices.Add(i);

        if (TryFitHolePlane(in precision, points3d, localIndices, kind, out var plane, out var surfaceType))
        {
            bool built = TryBuildSurfaceFromRing(
                in precision, mesh, vertices, plane, componentId, surfaceType);
            if (built && log is not null) log.HolesFilledViaPlane++;
#if DEBUG
            if (!built) HealerDiagnostics.HoleFillFailed++;
#endif
            return built;
        }

        // Wall/Ground: kein Ear-Clip (N General-Ebenen → CR-Überlast, Wall-TIN-Verbot).
        if (kind is HoleFillKind.Wall or HoleFillKind.Ground)
        {
#if DEBUG
            HealerDiagnostics.HoleFillFailed++;
#endif
            return false;
        }

        SurfaceType earType = kind == HoleFillKind.Roof ? SurfaceType.Roof : SurfaceType.None;
        int blocksBeforeEarClip = mesh.Blocks.Count;
        bool earClipped = TryEarClip(in precision, mesh, vertices, componentId, earType);
        if (earClipped)
        {
            for (int blockIndex = blocksBeforeEarClip; blockIndex < mesh.Blocks.Count; blockIndex++)
                mesh.Blocks[blockIndex].HoleFilledViaEarClip = true;
            if (log is not null) log.HolesFilledViaEarClip++;
        }
#if DEBUG
        else HealerDiagnostics.HoleFillFailed++;
#endif
        return earClipped;
    }

    /// <summary>
    /// Baut aus einer (bereits Vertex-Zyklus-geordneten) Randschleife eine neue Fläche mit der
    /// übergebenen Ebene und dem abgeleiteten <paramref name="surfaceType"/>.
    /// </summary>
    private static bool TryBuildSurfaceFromRing(
        in Precision precision,
        SolidMesh mesh,
        List<int> ring,
        Plane plane,
        int componentId,
        SurfaceType surfaceType)
    {
        var block = new SurfaceBlock
        {
            Index = mesh.Blocks.Count,
            SourceSurfaceIndex = -1,
            SurfaceType = surfaceType,
            Start = mesh.TriangleCount,
            Plane = plane,
            ComponentId = componentId,
        };
        block.PlaneFitGroups.Add(new PlaneFitGroup([], [.. ring]));
        mesh.Blocks.Add(block);

        var originals = new int[ring.Count];
        Array.Fill(originals, -1);
        var polygon = new SurfacePolygonData(new VertexRing([.. ring], originals), []);
        if (!SurfaceIngest.TryIngestOne(
            in precision, mesh, block, new SurfaceRingData(plane, [polygon], surfaceType)))
            return false;
        block.Count = mesh.TriangleCount - block.Start;
        return true;
    }

    /// <summary>
    /// Fallback nur für Roof/None: Ear-Clipping in 2D-Newell-Projektion; jedes Ohr eine eigene
    /// planare Fläche mit <paramref name="surfaceType"/>.
    /// </summary>
    private static bool TryEarClip(
        in Precision precision,
        SolidMesh mesh,
        List<int> cycle,
        int componentId,
        SurfaceType surfaceType)
    {
        if (cycle.Count < 3)
            return false;

        var normal = ComputeNewellNormal(mesh, cycle);
        if (normal is not { } n)
            return false;

        var worldZ = Vector256.Create(0.0, 0.0, 1.0, 0.0);
        var axisX = n.CrossProduct(worldZ);
        if (Vector256.Sum(axisX * axisX) < 1e-20)
            axisX = n.CrossProduct(Vector256.Create(1.0, 0.0, 0.0, 0.0));
        axisX /= Math.Sqrt(Vector256.Sum(axisX * axisX));
        var axisY = n.CrossProduct(axisX);

        var remaining = new List<int>(cycle);
        var proj = new List<Vector128<double>>(cycle.Count);
        foreach (int v in cycle)
        {
            var p = mesh.GetSearchPoint(v);
            proj.Add(Vector128.Create(Vector256.Dot(p, axisX), Vector256.Dot(p, axisY)));
        }

        double signedArea = 0;
        for (int i = 0; i < proj.Count; i++)
        {
            var a = proj[i];
            var b = proj[(i + 1) % proj.Count];
            signedArea += (a[0] * b[1]) - (b[0] * a[1]);
        }
        if (signedArea < 0)
        {
            remaining.Reverse();
            proj.Reverse();
        }

        int guard = (cycle.Count * cycle.Count) + 16;
        var triangles = new List<(int a, int b, int c)>(cycle.Count - 2);
        while (remaining.Count > 3 && guard-- > 0)
        {
            int earIndex = FindEar(proj);
            if (earIndex < 0)
                return false;

            int prevIdx = (earIndex - 1 + remaining.Count) % remaining.Count;
            int nextIdx = (earIndex + 1) % remaining.Count;

            triangles.Add((remaining[prevIdx], remaining[earIndex], remaining[nextIdx]));

            remaining.RemoveAt(earIndex);
            proj.RemoveAt(earIndex);
        }

        if (remaining.Count != 3)
            return false;
        triangles.Add((remaining[0], remaining[1], remaining[2]));

        foreach (var (a, b, c) in triangles)
            if (!TryBuildTriangleSurface(in precision, mesh, a, b, c, componentId, surfaceType))
                return false;
        return true;
    }

    private static void RollbackNewBlocks(SolidMesh mesh, int initialBlockCount)
    {
        for (int index = mesh.Blocks.Count - 1; index >= initialBlockCount; index--)
        {
            var block = mesh.Blocks[index];
            foreach (int triangle in block.TriangleIndices.ToArray())
                mesh.DeleteTriangle(triangle);
            mesh.Blocks.RemoveAt(index);
        }
    }

    /// <summary>Newell-Normale: liefert für JEDE geschlossene Punktfolge (planar oder nicht) eine sinnvolle Referenzrichtung, im Gegensatz zu einem Ebenen-Fit, der bei zu großer Abweichung scheitert.</summary>
    private static Vector256<double>? ComputeNewellNormal(SolidMesh mesh, List<int> cycle)
    {
        var normal = Vector256<double>.Zero;
        for (int i = 0; i < cycle.Count; i++)
        {
            var p1 = mesh.GetSearchPoint(cycle[i]);
            var p2 = mesh.GetSearchPoint(cycle[(i + 1) % cycle.Count]);
            normal += Vector256.Create(
                (p1[1] - p2[1]) * (p1[2] + p2[2]),
                (p1[2] - p2[2]) * (p1[0] + p2[0]),
                (p1[0] - p2[0]) * (p1[1] + p2[1]),
                0.0);
        }

        double lenSq = Vector256.Sum(normal * normal);
        if (lenSq < 1e-20)
            return null; // vollstaendig entartet (z. B. alle Punkte kollinear)

        return normal / Math.Sqrt(lenSq);
    }

    /// <summary>Sucht ein gültiges Ohr in der 2D-projizierten, CCW-normierten Randschleife: konvex UND kein anderer Randpunkt im Dreieck.</summary>
    private static int FindEar(List<Vector128<double>> proj)
    {
        int n = proj.Count;
        for (int i = 0; i < n; i++)
        {
            var prev = proj[(i - 1 + n) % n];
            var cur = proj[i];
            var next = proj[(i + 1) % n];

            if (Cross2D(cur - prev, next - cur) <= 0)
                continue; // reflex (oder entartet) -- kein Ohr-Kandidat

            bool anyInside = false;
            for (int j = 0; j < n; j++)
            {
                if (j == i || j == (i - 1 + n) % n || j == (i + 1) % n) continue;
                if (PointInTriangle2D(proj[j], prev, cur, next)) { anyInside = true; break; }
            }
            if (!anyInside)
                return i;
        }
        return -1;
    }

    private static double Cross2D(Vector128<double> a, Vector128<double> b) => (a[0] * b[1]) - (a[1] * b[0]);

    private static bool PointInTriangle2D(Vector128<double> p, Vector128<double> a, Vector128<double> b, Vector128<double> c)
    {
        double d1 = Cross2D(b - a, p - a);
        double d2 = Cross2D(c - b, p - b);
        double d3 = Cross2D(a - c, p - c);
        bool hasNeg = d1 < 0 || d2 < 0 || d3 < 0;
        bool hasPos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNeg && hasPos);
    }

    /// <summary>Baut ein einzelnes Ohr-Dreieck als eigene, triviale (immer plane) Fläche.</summary>
    private static bool TryBuildTriangleSurface(
        in Precision precision,
        SolidMesh mesh,
        int a,
        int b,
        int c,
        int componentId,
        SurfaceType surfaceType)
    {
        var points3d = new[] { mesh.GetSearchPoint(a), mesh.GetSearchPoint(b), mesh.GetSearchPoint(c) };
        var localIndices = new BitSet();
        localIndices.Add(0); localIndices.Add(1); localIndices.Add(2);

        if (!PlaneFit.TryGeneral(in precision, points3d.AsSpan(), localIndices, out var plane, new BitSet()))
            return false;

        return TryBuildSurfaceFromRing(in precision, mesh, [a, b, c], plane, componentId, surfaceType);
    }
}

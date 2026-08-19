using CityGmlGeometry;

using CityGmlHealer.Mesh;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 6: eigenstaendige Solid-Vereinfachung nach <see cref="SurfaceMerge"/>. Sie untersucht die
/// physischen Kanten jeder geschlossenen Solid-Komponente und entfernt einen Zwischenvertex nur,
/// wenn beide angrenzenden Kantensegmente exakt denselben zwei Surface-Bloecken gehoeren und der
/// Punkt in beiden flaechenbezogenen Originalkoordinaten innerhalb
/// <see cref="Precision.PointThreshold"/> auf der Verbindungsstrecke seiner Nachbarn liegt.
///
/// Die Mutation ist je Vertex transaktional: Zuerst werden die Randpolygone aller angrenzenden
/// Surfaces ohne den Kandidaten aufgebaut und vollstaendig constrained neu trianguliert. Erst wenn
/// jede Neu-Triangulation erfolgreich war, ersetzen sie gemeinsam die alten Bloecke. Dadurch kann
/// niemals nur eine Seite einer Solidkante vereinfacht werden; innere Dreiecke und Constraints der
/// betroffenen Surfaces werden vollstaendig verworfen und neu erzeugt. Die unveraenderte globale
/// Koordinatenquelle bleibt erhalten -- nur die virtuelle Verwendung des Vertex entfaellt.
/// Voneinander unabhaengige Kandidaten werden gebuendelt, sodass jede betroffene Surface pro
/// Durchlauf hoechstens einmal neu trianguliert wird.
/// </summary>
public static class CollinearCleanup
{
    private readonly record struct IncidentEdge(VertexId Neighbor, BlockId FirstBlock, BlockId SecondBlock);
    private readonly record struct Candidate(
        VertexId Vertex, VertexId FirstNeighbor, VertexId SecondNeighbor, BlockId FirstBlock, BlockId SecondBlock);
    private readonly record struct RingInfo(VertexRing Ring, Vector128<double>[] Points, double AbsoluteArea);
    private readonly record struct Replacement(SurfaceBlock Original, SurfaceBlock Temporary);

    private struct EdgeOwnership
    {
        public int Count;
        public BlockId FirstBlock;
        public BlockId SecondBlock;

        public void Add(BlockId block)
        {
            if (Count == 0) FirstBlock = block;
            else if (Count == 1) SecondBlock = block;
            Count++;
        }
    }

    private struct VertexIncidence
    {
        public int Count;
        public IncidentEdge First;
        public IncidentEdge Second;

        public void Add(IncidentEdge edge)
        {
            if (Count == 0) First = edge;
            else if (Count == 1) Second = edge;
            Count++;
        }
    }

    private sealed class Workspace(int vertexCapacity)
    {
        public readonly Dictionary<(VertexId a, VertexId b), EdgeOwnership> EdgeOwners = [];
        public readonly Dictionary<VertexId, VertexIncidence> Incidence = [];
        public readonly Dictionary<VertexId, HalfEdgeId> FixedByOrigin = [];
        public readonly List<HalfEdgeId> RingEdges = [];
        public readonly List<Candidate> Candidates = [];
        public readonly List<Candidate> Batch = [];
        public readonly List<Candidate> SingleCandidate = new(1);
        public readonly Dictionary<BlockId, List<VertexId>> RemovalsByBlock = [];
        public readonly List<BlockId> AffectedBlocks = [];
        public readonly List<Replacement> Replacements = [];
        public readonly List<TriangleId> TriangleScratch = [];
        public readonly BitSet Blocked = new(vertexCapacity);
        public readonly BitSet FoundVertices = new(vertexCapacity);
        public readonly BitSet RingVertices = new(vertexCapacity);
    }

    /// <summary>
    /// Vereinfacht alle sicher entfernbaren Zwischenvertices. Nach jedem erfolgreichen Austausch
    /// wird der solid-weite Kantenindex neu aufgebaut, weil dadurch unmittelbar weitere Vertices
    /// entfernbar werden koennen.
    /// </summary>
    public static bool TrySimplifySolidEdges(in Precision precision, SolidMesh mesh, HealingLog? log = null)
        => TrySimplifySolidEdges(in precision, mesh, log, out _, out _);

    /// <summary>
    /// Wie <see cref="TrySimplifySolidEdges(in Precision, SolidMesh, HealingLog?)"/>, liefert bei
    /// einem Fehlschlag der Hauptphasen-Endvalidierung zusätzlich die tatsächliche
    /// <see cref="Stitching.StitchingFailure"/> und die verbleibenden offenen Halbkanten -- damit
    /// <c>collinear-cleanup-failed</c> denselben strukturierten Grund melden kann wie ein
    /// vergleichbarer Fehlschlag in <see cref="Stitching"/> selbst (z. B. <c>orientation-conflict</c>,
    /// ausgelöst durch die lokale Neu-Triangulation der von einer Entfernung betroffenen Surfaces),
    /// statt nur eines kontextlosen <c>false</c>.
    /// </summary>
    internal static bool TrySimplifySolidEdges(
        in Precision precision, SolidMesh mesh, HealingLog? log,
        out List<HalfEdgeId> openHalfEdgesOut, out Stitching.StitchingFailure failure)
    {
        var workspace = new Workspace(mesh.VertexCount);
        while (true)
        {
            var candidates = CollectCandidates(in precision, mesh, workspace);
            if (candidates.Count == 0)
                break;

            // Unabhaengige Kandidaten duerfen gemeinsam entfernt werden: Kein ausgewaehlter Vertex
            // ist direkter Nachbar eines anderen. Damit bleiben alle einzeln geprueften lokalen
            // Kollinearitaetsaussagen fuer diesen Batch gueltig, waehrend jede betroffene Surface
            // nur einmal neu trianguliert werden muss.
            var batch = SelectIndependentBatch(candidates, workspace);
            if (TryRemoveBatch(in precision, mesh, batch, workspace))
            {
                if (log is not null) log.CollinearVerticesRemoved += batch.Count;
                continue;
            }

            // Seltene geometrische Wechselwirkung innerhalb eines ansonsten unabhaengigen Batchs:
            // einzeln weiterarbeiten, statt alle gueltigen Vereinfachungen zu verlieren.
            bool removedOne = false;
            foreach (var candidate in batch)
            {
                workspace.SingleCandidate.Clear();
                workspace.SingleCandidate.Add(candidate);
                if (!TryRemoveBatch(in precision, mesh, workspace.SingleCandidate, workspace))
                {
#if DEBUG
                    Interlocked.Increment(ref HealerDiagnostics.CollinearVerticesSkipped);
#endif
                    continue;
                }
                if (log is not null) log.CollinearVerticesRemoved++;
                removedOne = true;
                break;
            }

            if (!removedOne)
                break;
        }

        // Hauptphasen-Endvalidierung: Alle neu erzeugten Surface-Raender muessen wieder exakt
        // paarbar sein und jede Solid-Komponente geschlossen bleiben. Bei einem Fehler verwirft
        // Healer.TryHeal das gesamte Arbeitsmesh und gibt unveraendert das Eingabemodell zurueck.
        openHalfEdgesOut = [];
        failure = default;
        bool stitched = Stitching.TryStitchAll(mesh, out openHalfEdgesOut, out failure);
        return stitched && openHalfEdgesOut.Count == 0;
    }

    private static List<Candidate> CollectCandidates(
        in Precision precision, SolidMesh mesh, Workspace workspace)
    {
        var edgeOwners = workspace.EdgeOwners;
        edgeOwners.Clear();
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0 || block.ComponentId < 0)
                continue;
            if (!Stitching.TryBuildFixedRingIndex(mesh, block, workspace.FixedByOrigin))
                continue;

            foreach (var start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(
                    mesh, block, start, workspace.FixedByOrigin, workspace.RingEdges))
                    continue;
                foreach (var edge in workspace.RingEdges)
                {
                    var a = mesh.OriginVertex(edge); var b = mesh.DestVertex(edge);
                    var key = a.Value < b.Value ? (a, b) : (b, a);
                    ref EdgeOwnership owners = ref CollectionsMarshal.GetValueRefOrAddDefault(
                        edgeOwners, key, out _);
                    owners.Add(block.Index);
                }
            }
        }

        var incidence = workspace.Incidence;
        incidence.Clear();
        foreach (var (key, owners) in edgeOwners)
        {
            // Eine manifold Solidkante besitzt auf jedem Segment exakt zwei Surface-Eigentuemer.
            // Gruppen mit mehr Eigentuemern koennen Beruehrungen mehrerer Solids darstellen.
            if (owners.Count != 2 || owners.FirstBlock == owners.SecondBlock)
                continue;

            var firstBlock = owners.FirstBlock.Value < owners.SecondBlock.Value ? owners.FirstBlock : owners.SecondBlock;
            var secondBlock = owners.FirstBlock.Value < owners.SecondBlock.Value ? owners.SecondBlock : owners.FirstBlock;
            if (mesh.Blocks[firstBlock].ComponentId != mesh.Blocks[secondBlock].ComponentId)
                continue;

            AddIncidence(key.a, new IncidentEdge(key.b, firstBlock, secondBlock));
            AddIncidence(key.b, new IncidentEdge(key.a, firstBlock, secondBlock));
        }

        void AddIncidence(VertexId vertex, IncidentEdge edge)
        {
            ref VertexIncidence edges = ref CollectionsMarshal.GetValueRefOrAddDefault(
                incidence, vertex, out _);
            edges.Add(edge);
        }

        var candidates = workspace.Candidates;
        candidates.Clear();
        foreach (var (vertex, edges) in incidence)
        {
            if (edges.Count != 2
                || edges.First.FirstBlock != edges.Second.FirstBlock
                || edges.First.SecondBlock != edges.Second.SecondBlock)
                continue;

            var first = edges.First.Neighbor;
            var second = edges.Second.Neighbor;
            if (first == second)
                continue;

            if (IsRemovableOnSurface(in precision, mesh,
                    mesh.Blocks[edges.First.FirstBlock], first, vertex, second)
                && IsRemovableOnSurface(in precision, mesh,
                    mesh.Blocks[edges.First.SecondBlock], first, vertex, second))
                candidates.Add(new Candidate(vertex, first, second,
                    edges.First.FirstBlock, edges.First.SecondBlock));
        }
        candidates.Sort(static (a, b) => a.Vertex.Value.CompareTo(b.Vertex.Value));
        return candidates;
    }

    private static List<Candidate> SelectIndependentBatch(
        List<Candidate> candidates, Workspace workspace)
    {
        var blocked = workspace.Blocked;
        blocked.Clear();
        var result = workspace.Batch;
        result.Clear();
        result.EnsureCapacity(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (blocked.Contains(candidate.Vertex))
                continue;
            result.Add(candidate);
            blocked.Set(candidate.Vertex);
            blocked.Set(candidate.FirstNeighbor);
            blocked.Set(candidate.SecondNeighbor);
        }
        return result;
    }

    private static bool IsRemovableOnSurface(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, VertexId a, VertexId vertex, VertexId b)
    {
        var pa = mesh.GetSurfacePoint(block, a);
        var pv = mesh.GetSurfacePoint(block, vertex);
        var pb = mesh.GetSurfacePoint(block, b);
        var direction = pb - pa;
        double lengthSquared = Vector256.Dot(direction, direction);
        if (!(lengthSquared > 1e-20))
            return false;

        double t = Vector256.Dot(pv - pa, direction) / lengthSquared;
        if (!(t > 0.0 && t < 1.0))
            return false;
        var difference = pv - (pa + (direction * t));
        return Vector256.Dot(difference, difference) <= precision.PointThresholdSquared;
    }

    private static bool TryRemoveBatch(
        in Precision precision, SolidMesh mesh, List<Candidate> candidates, Workspace workspace)
    {
        using var transaction = mesh.BeginBlockTransaction();
        var removalsByBlock = workspace.RemovalsByBlock;
        var affectedBlocks = workspace.AffectedBlocks;
        foreach (var block in affectedBlocks) removalsByBlock[block].Clear();
        affectedBlocks.Clear();
        foreach (var candidate in candidates)
        {
            Add(candidate.FirstBlock, candidate.Vertex);
            Add(candidate.SecondBlock, candidate.Vertex);
        }
        affectedBlocks.Sort(static (a, b) => a.Value.CompareTo(b.Value));
        var replacements = workspace.Replacements;
        replacements.Clear();

        void Add(BlockId block, VertexId vertex)
        {
            if (!removalsByBlock.TryGetValue(block, out var removals))
                removalsByBlock[block] = removals = [];
            if (removals.Count == 0) affectedBlocks.Add(block);
            removals.Add(vertex);
        }

        foreach (var blockIndex in affectedBlocks)
        {
            var removedVertices = removalsByBlock[blockIndex];
            var original = mesh.Blocks[blockIndex];
            if (!TryBuildSurfaceWithoutVertices(
                mesh, original, removedVertices, workspace, out var data))
                return false;

            var temporary = new SurfaceBlock
            {
                Index = new BlockId(mesh.Blocks.Count),
                SourceSurfaceIndex = original.SourceSurfaceIndex,
                SurfaceType = original.SurfaceType,
                Start = new TriangleId(mesh.TriangleCount),
                Plane = original.Plane,
                ComponentId = original.ComponentId,
                FullyStitched = original.FullyStitched,
            };
            temporary.PlaneFitGroups.AddRange(original.PlaneFitGroups);
            mesh.Blocks.Add(temporary);
            replacements.Add(new Replacement(original, temporary));

            if (!SurfaceIngest.TryIngestOne(in precision, mesh, temporary, data))
                return false;
            temporary.Count = temporary.TriangleIndices.Count;
        }

        foreach (var replacement in replacements)
            DeleteTriangles(mesh, replacement.Original.TriangleIndices, workspace.TriangleScratch);
        foreach (var replacement in replacements)
            CommitReplacement(mesh, replacement.Original, replacement.Temporary,
                workspace.TriangleScratch);
        for (int i = replacements.Count - 1; i >= 0; i--)
            mesh.Blocks.RemoveAt(replacements[i].Temporary.Index);
        transaction.Commit();
        return true;
    }

    private static bool TryBuildSurfaceWithoutVertices(
        SolidMesh mesh, SurfaceBlock block, List<VertexId> removedVertices,
        Workspace workspace, out SurfaceRingData data)
    {
        data = null!;
        var exteriors = new List<RingInfo>(block.ExteriorBoundaryRingStarts.Count);
        var interiors = new List<RingInfo>(block.InteriorBoundaryRingStarts.Count);
        var foundVertices = workspace.FoundVertices;
        foundVertices.Clear();
        if (!Stitching.TryBuildFixedRingIndex(mesh, block, workspace.FixedByOrigin))
            return false;

        foreach (var start in block.ExteriorBoundaryRingStarts)
        {
            if (!TryReadRing(mesh, block, start, removedVertices, foundVertices,
                workspace, out var ring))
                return false;
            exteriors.Add(ring);
        }
        foreach (var start in block.InteriorBoundaryRingStarts)
        {
            if (!TryReadRing(mesh, block, start, removedVertices, foundVertices,
                workspace, out var ring))
                return false;
            interiors.Add(ring);
        }
        if (foundVertices.Count != removedVertices.Count || exteriors.Count == 0)
            return false;

        exteriors.Sort(static (a, b) => b.AbsoluteArea.CompareTo(a.AbsoluteArea));
        var holesByExterior = new List<VertexRing>[exteriors.Count];
        for (int i = 0; i < holesByExterior.Length; i++) holesByExterior[i] = [];
        foreach (var hole in interiors)
        {
            int owner = -1;
            double ownerArea = double.MaxValue;
            for (int i = 0; i < exteriors.Count; i++)
            {
                if (exteriors[i].AbsoluteArea >= ownerArea
                    || !PointInRing(exteriors[i].Points, hole.Points[0]))
                    continue;
                owner = i;
                ownerArea = exteriors[i].AbsoluteArea;
            }
            if (owner < 0)
                return false;
            holesByExterior[owner].Add(hole.Ring);
        }

        var polygons = new SurfacePolygonData[exteriors.Count];
        for (int i = 0; i < polygons.Length; i++)
            polygons[i] = new SurfacePolygonData(exteriors[i].Ring, [.. holesByExterior[i]]);
        data = new SurfaceRingData(block.Plane, polygons, block.SurfaceType);
        return true;
    }

    private static bool TryReadRing(
        SolidMesh mesh,
        SurfaceBlock block,
        HalfEdgeId start,
        List<VertexId> removedVertices,
        BitSet foundVertices,
        Workspace workspace,
        out RingInfo result)
    {
        result = default;
        var edges = workspace.RingEdges;
        if (!Stitching.TryCollectFixedRing(
            mesh, block, start, workspace.FixedByOrigin, edges))
            return false;

        int remaining = 0;
        foreach (var edge in edges)
            if (!removedVertices.Contains(mesh.OriginVertex(edge))) remaining++;
        if (remaining < 3)
            return false;

        var vertices = new VertexId[remaining];
        var originals = new int[remaining];
        var points = new Vector128<double>[remaining];
        var ringVertices = workspace.RingVertices;
        ringVertices.Clear();
        int index = 0;
        foreach (var edge in edges)
        {
            var vertex = mesh.OriginVertex(edge);
            if (removedVertices.Contains(vertex))
            {
                if (!foundVertices.Add(vertex))
                    return false;
                continue;
            }
            if (!ringVertices.Add(vertex))
                return false;
            var original = mesh.GetOriginalPointIndex(block, vertex);
            vertices[index] = vertex;
            originals[index] = original.Value;
            points[index] = block.Plane.ProjectToLocal(original.HasValue
                ? mesh.OriginalPoints[original.Value]
                : mesh.GetSearchPoint(vertex));
            index++;
        }

        double area = Math.Abs(SignedArea(points));
        if (!(area > 1e-20))
            return false;
        result = new RingInfo(new VertexRing(vertices, originals), points, area);
        return true;
    }

    private static double SignedArea(ReadOnlySpan<Vector128<double>> points)
    {
        double area = 0.0;
        for (int i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Length];
            area += (a[0] * b[1]) - (b[0] * a[1]);
        }
        return area * 0.5;
    }

    private static bool PointInRing(Vector128<double>[] ring, Vector128<double> point)
    {
        bool inside = false;
        var a = ring[^1];
        foreach (var b in ring)
        {
            if ((a[1] > point[1]) != (b[1] > point[1])
                && point[0] < ((b[0] - a[0]) * (point[1] - a[1]) / (b[1] - a[1])) + a[0])
                inside = !inside;
            a = b;
        }
        return inside;
    }

    private static void CommitReplacement(
        SolidMesh mesh, SurfaceBlock original, SurfaceBlock temporary, List<TriangleId> triangleScratch)
    {
        original.BoundaryRingStarts.Clear();
        original.ExteriorBoundaryRingStarts.Clear();
        original.InteriorBoundaryRingStarts.Clear();
        original.OriginalPointOfVertex.Clear();

        triangleScratch.Clear();
        triangleScratch.AddRange(temporary.TriangleIndices);
        foreach (var triangle in triangleScratch)
            mesh.ReassignTriangleSurface(triangle, original.Index);
        original.BoundaryRingStarts.AddRange(temporary.BoundaryRingStarts);
        original.ExteriorBoundaryRingStarts.AddRange(temporary.ExteriorBoundaryRingStarts);
        original.InteriorBoundaryRingStarts.AddRange(temporary.InteriorBoundaryRingStarts);
        foreach (var item in temporary.OriginalPointOfVertex)
            original.OriginalPointOfVertex.Add(item.Key, item.Value);
        original.Start = temporary.Start;
        original.Count = original.TriangleIndices.Count;
        original.FullyStitched = temporary.FullyStitched;
    }

    private static void DeleteTriangles(
        SolidMesh mesh, List<TriangleId> triangles, List<TriangleId> triangleScratch)
    {
        triangleScratch.Clear();
        triangleScratch.AddRange(triangles);
        foreach (var triangle in triangleScratch)
            mesh.DeleteTriangle(triangle);
    }
}

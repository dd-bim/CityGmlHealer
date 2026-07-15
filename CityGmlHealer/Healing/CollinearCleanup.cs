using CityGmlGeometry;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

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
    private readonly record struct EdgeOwner(int Block, int Edge);
    private sealed record PhysicalEdge(int A, int B, int[] Owners);
    private readonly record struct Candidate(int Vertex, int FirstNeighbor, int SecondNeighbor, int[] Blocks);
    private sealed record RingInfo(VertexRing Ring, Vector128<double>[] Points, double AbsoluteArea);
    private readonly record struct Replacement(SurfaceBlock Original, SurfaceBlock Temporary);

    /// <summary>
    /// Vereinfacht alle sicher entfernbaren Zwischenvertices. Nach jedem erfolgreichen Austausch
    /// wird der solid-weite Kantenindex neu aufgebaut, weil dadurch unmittelbar weitere Vertices
    /// entfernbar werden koennen.
    /// </summary>
    public static bool TrySimplifySolidEdges(in Precision precision, SolidMesh mesh)
    {
        while (true)
        {
            var candidates = CollectCandidates(in precision, mesh);
            if (candidates.Count == 0)
                break;

            // Unabhaengige Kandidaten duerfen gemeinsam entfernt werden: Kein ausgewaehlter Vertex
            // ist direkter Nachbar eines anderen. Damit bleiben alle einzeln geprueften lokalen
            // Kollinearitaetsaussagen fuer diesen Batch gueltig, waehrend jede betroffene Surface
            // nur einmal neu trianguliert werden muss.
            var batch = SelectIndependentBatch(candidates);
            if (TryRemoveBatch(in precision, mesh, batch))
            {
#if DEBUG
                HealerDiagnostics.CollinearVerticesRemoved += batch.Count;
#endif
                continue;
            }

            // Seltene geometrische Wechselwirkung innerhalb eines ansonsten unabhaengigen Batchs:
            // einzeln weiterarbeiten, statt alle gueltigen Vereinfachungen zu verlieren.
            bool removedOne = false;
            foreach (var candidate in batch)
            {
                if (!TryRemoveBatch(in precision, mesh, [candidate]))
                {
#if DEBUG
                    HealerDiagnostics.CollinearVerticesSkipped++;
#endif
                    continue;
                }
#if DEBUG
                HealerDiagnostics.CollinearVerticesRemoved++;
#endif
                removedOne = true;
                break;
            }

            if (!removedOne)
                break;
        }

        // Hauptphasen-Endvalidierung: Alle neu erzeugten Surface-Raender muessen wieder exakt
        // paarbar sein und jede Solid-Komponente geschlossen bleiben. Bei einem Fehler verwirft
        // Healer.TryHeal das gesamte Arbeitsmesh und gibt unveraendert das Eingabemodell zurueck.
        return Stitching.TryStitchAll(mesh, out var openHalfEdges) && openHalfEdges.Count == 0;
    }

    private static List<Candidate> CollectCandidates(in Precision precision, SolidMesh mesh)
    {
        var edgeOwners = new Dictionary<(int a, int b), List<EdgeOwner>>();
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0 || block.ComponentId < 0)
                continue;

            foreach (int start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring))
                    continue;
                foreach (int edge in ring)
                {
                    int a = mesh.OriginVertex(edge), b = mesh.DestVertex(edge);
                    var key = a < b ? (a, b) : (b, a);
                    if (!edgeOwners.TryGetValue(key, out var owners))
                        edgeOwners[key] = owners = [];
                    owners.Add(new EdgeOwner(block.Index, edge));
                }
            }
        }

        var incidence = new Dictionary<int, List<PhysicalEdge>>();
        foreach (var (key, rawOwners) in edgeOwners)
        {
            int[] owners = rawOwners.Select(static owner => owner.Block).Distinct().Order().ToArray();
            // Eine manifold Solidkante besitzt auf jedem Segment exakt zwei Surface-Eigentuemer.
            // Gruppen mit mehr Eigentuemern koennen Beruehrungen mehrerer Solids darstellen.
            if (owners.Length != 2 || rawOwners.Count != 2
                || mesh.Blocks[owners[0]].ComponentId != mesh.Blocks[owners[1]].ComponentId)
                continue;

            var edge = new PhysicalEdge(key.a, key.b, owners);
            Add(key.a, edge);
            Add(key.b, edge);
        }

        void Add(int vertex, PhysicalEdge edge)
        {
            if (!incidence.TryGetValue(vertex, out var edges))
                incidence[vertex] = edges = [];
            edges.Add(edge);
        }

        var candidates = new List<Candidate>();
        foreach (var (vertex, edges) in incidence.OrderBy(static item => item.Key))
        {
            if (edges.Count != 2 || !edges[0].Owners.SequenceEqual(edges[1].Owners))
                continue;

            int first = edges[0].A == vertex ? edges[0].B : edges[0].A;
            int second = edges[1].A == vertex ? edges[1].B : edges[1].A;
            if (first == second)
                continue;

            bool collinearOnEverySurface = true;
            foreach (int blockIndex in edges[0].Owners)
            {
                if (!IsRemovableOnSurface(in precision, mesh, mesh.Blocks[blockIndex], first, vertex, second))
                {
                    collinearOnEverySurface = false;
                    break;
                }
            }
            if (collinearOnEverySurface)
                candidates.Add(new Candidate(vertex, first, second, edges[0].Owners));
        }
        return candidates;
    }

    private static List<Candidate> SelectIndependentBatch(List<Candidate> candidates)
    {
        var blocked = new HashSet<int>();
        var result = new List<Candidate>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (blocked.Contains(candidate.Vertex))
                continue;
            result.Add(candidate);
            blocked.Add(candidate.Vertex);
            blocked.Add(candidate.FirstNeighbor);
            blocked.Add(candidate.SecondNeighbor);
        }
        return result;
    }

    private static bool IsRemovableOnSurface(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, int a, int vertex, int b)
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

    private static bool TryRemoveBatch(in Precision precision, SolidMesh mesh, List<Candidate> candidates)
    {
        int generatedVertexCount = mesh.GeneratedVertexCount;
        var removalsByBlock = new SortedDictionary<int, HashSet<int>>();
        foreach (var candidate in candidates)
        {
            foreach (int block in candidate.Blocks)
            {
                if (!removalsByBlock.TryGetValue(block, out var removals))
                    removalsByBlock[block] = removals = [];
                removals.Add(candidate.Vertex);
            }
        }
        var replacements = new List<Replacement>(removalsByBlock.Count);

        foreach (var (blockIndex, removedVertices) in removalsByBlock)
        {
            var original = mesh.Blocks[blockIndex];
            if (!TryBuildSurfaceWithoutVertices(mesh, original, removedVertices, out var data))
            {
                Rollback(mesh, replacements, generatedVertexCount);
                return false;
            }

            var temporary = new SurfaceBlock
            {
                Index = mesh.Blocks.Count,
                SourceSurfaceIndex = original.SourceSurfaceIndex,
                SurfaceType = original.SurfaceType,
                Start = mesh.TriangleCount,
                Plane = original.Plane,
                ComponentId = original.ComponentId,
                FullyStitched = original.FullyStitched,
            };
            temporary.PlaneFitGroups.AddRange(original.PlaneFitGroups);
            mesh.Blocks.Add(temporary);
            replacements.Add(new Replacement(original, temporary));

            if (!SurfaceIngest.TryIngestOne(in precision, mesh, temporary, data))
            {
                Rollback(mesh, replacements, generatedVertexCount);
                return false;
            }
            temporary.Count = temporary.TriangleIndices.Count;
        }

        foreach (var replacement in replacements)
        {
            foreach (int triangle in replacement.Original.TriangleIndices.ToArray())
                mesh.DeleteTriangle(triangle);
        }
        foreach (var replacement in replacements)
            CommitReplacement(mesh, replacement.Original, replacement.Temporary);
        for (int i = replacements.Count - 1; i >= 0; i--)
            mesh.Blocks.RemoveAt(replacements[i].Temporary.Index);
        return true;
    }

    private static bool TryBuildSurfaceWithoutVertices(
        SolidMesh mesh, SurfaceBlock block, HashSet<int> removedVertices, out SurfaceRingData data)
    {
        data = null!;
        var exteriors = new List<RingInfo>(block.ExteriorBoundaryRingStarts.Count);
        var interiors = new List<RingInfo>(block.InteriorBoundaryRingStarts.Count);
        var foundVertices = new HashSet<int>();

        foreach (int start in block.ExteriorBoundaryRingStarts)
        {
            if (!TryReadRing(mesh, block, start, removedVertices, foundVertices, out var ring))
                return false;
            exteriors.Add(ring);
        }
        foreach (int start in block.InteriorBoundaryRingStarts)
        {
            if (!TryReadRing(mesh, block, start, removedVertices, foundVertices, out var ring))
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
        data = new SurfaceRingData(block.Plane, polygons);
        return true;
    }

    private static bool TryReadRing(
        SolidMesh mesh,
        SurfaceBlock block,
        int start,
        HashSet<int> removedVertices,
        HashSet<int> foundVertices,
        out RingInfo result)
    {
        result = null!;
        if (!Stitching.TryCollectFixedRing(mesh, block, start, out var edges))
            return false;

        var vertices = new List<int>(edges.Length - 1);
        var originals = new List<int>(edges.Length - 1);
        var points = new List<Vector128<double>>(edges.Length - 1);
        foreach (int edge in edges)
        {
            int vertex = mesh.OriginVertex(edge);
            if (removedVertices.Contains(vertex))
            {
                if (!foundVertices.Add(vertex))
                    return false;
                continue;
            }
            int original = mesh.GetOriginalPointIndex(block, vertex);
            vertices.Add(vertex);
            originals.Add(original);
            points.Add(block.Plane.ProjectToLocal(original >= 0
                ? mesh.OriginalPoints[original]
                : mesh.GetSearchPoint(vertex)));
        }
        if (vertices.Count < 3 || vertices.Distinct().Count() != vertices.Count)
            return false;

        double area = Math.Abs(SignedArea(points));
        if (!(area > 1e-20))
            return false;
        result = new RingInfo(new VertexRing([.. vertices], [.. originals]), [.. points], area);
        return true;
    }

    private static double SignedArea(List<Vector128<double>> points)
    {
        double area = 0.0;
        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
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

    private static void CommitReplacement(SolidMesh mesh, SurfaceBlock original, SurfaceBlock temporary)
    {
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
        original.FullyStitched = temporary.FullyStitched;
    }

    private static void Rollback(SolidMesh mesh, List<Replacement> replacements, int generatedVertexCount)
    {
        for (int i = replacements.Count - 1; i >= 0; i--)
        {
            var temporary = replacements[i].Temporary;
            foreach (int triangle in temporary.TriangleIndices.ToArray())
                mesh.DeleteTriangle(triangle);
            mesh.Blocks.RemoveAt(temporary.Index);
        }
        mesh.TruncateGeneratedVertices(generatedVertexCount);
    }
}

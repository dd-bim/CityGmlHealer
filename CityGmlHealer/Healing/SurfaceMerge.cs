using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 5: Verschmilzt ausschließlich direkt benachbarte, bereits gestitchte Surfaces derselben Solid-
/// Komponente. Zulässig sind gleiche <see cref="SurfaceType"/>s sowie Kombinationen mit einer durch
/// <see cref="HoleClosing"/> erzeugten <see cref="SurfaceType.None"/>-Fläche.
///
/// Ein Merge ist transaktional: gemeinsamer gruppierter Plane-Fit, neue Randpolygone und eine
/// vollständige constrained Neu-Triangulation entstehen zuerst in einem temporären Block. Erst nach
/// deren Erfolg werden beide alten Triangulationen ersetzt. Damit bleiben keine inneren Seam-Kanten,
/// Constraints oder Dreiecke zurück; reine Seam-Vertices entfallen automatisch.
/// </summary>
public static class SurfaceMerge
{
    private readonly record struct CandidatePair(int First, int Second);
    private sealed record RingInfo(VertexRing Ring, Vector128<double>[] Points, double AbsoluteArea);

    public static void MergeCoplanarNeighbors(in Precision precision, SolidMesh mesh)
    {
        while (true)
        {
            bool mergedAny = false;
            foreach (var candidate in CollectCandidatePairs(mesh))
            {
                if (!TryMergePair(in precision, mesh, candidate))
                    continue;
                mergedAny = true;
#if DEBUG
                HealerDiagnostics.SurfaceMerges++;
#endif
                break; // Halbkanten nach der Neu-Triangulation komplett neu bestimmen.
            }

            if (!mergedAny)
                return;
        }
    }

    /// <summary>Sammelt ausschließlich durch eine exakt gepaarte Fixed-Kante direkte Nachbarn.</summary>
    private static List<CandidatePair> CollectCandidatePairs(SolidMesh mesh)
    {
        var owners = new Dictionary<(int a, int b), List<int>>();
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0) continue;
            foreach (int triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle)) continue;
                int baseEdge = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                {
                    int edge = baseEdge + corner;
                    if (!mesh.IsFixed(edge)) continue;
                    int a = mesh.OriginVertex(edge), b = mesh.DestVertex(edge);
                    var key = a < b ? (a, b) : (b, a);
                    if (!owners.TryGetValue(key, out var list))
                        owners[key] = list = [];
                    list.Add(block.Index);
                }
            }
        }

        var unique = new HashSet<(int first, int second)>();
        foreach (var list in owners.Values)
        {
            if (list.Count != 2 || list[0] == list[1]) continue;
            int first = Math.Min(list[0], list[1]);
            int second = Math.Max(list[0], list[1]);
            if (mesh.Blocks[first].ComponentId == mesh.Blocks[second].ComponentId)
                unique.Add((first, second));
        }

        var result = new List<CandidatePair>(unique.Count);
        foreach (var (first, second) in unique.OrderBy(static pair => pair.first).ThenBy(static pair => pair.second))
            result.Add(new CandidatePair(first, second));
        return result;
    }

    private static bool TryMergePair(
        in Precision precision, SolidMesh mesh, CandidatePair candidate)
    {
        var first = mesh.Blocks[candidate.First];
        var second = mesh.Blocks[candidate.Second];
        if (first.TriangleIndices.Count == 0 || second.TriangleIndices.Count == 0
            || first.ComponentId != second.ComponentId
            || !TypesCompatible(first.SurfaceType, second.SurfaceType, out var mergedType))
            return false;

        (SurfaceBlock primary, SurfaceBlock secondary) = SelectSurvivor(first, second);

        PlaneKind kind = mergedType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General,
        };

        var groups = new List<PlaneFitGroup>(primary.PlaneFitGroups.Count + secondary.PlaneFitGroups.Count);
        groups.AddRange(primary.PlaneFitGroups);
        groups.AddRange(secondary.PlaneFitGroups);
        if (!TryFitGroups(in precision, mesh, groups, kind, primary.Plane, out var refitted))
            return false;
        if (!TryBuildMergedSurfaceData(mesh, primary, secondary, refitted, out var data))
            return false;

        var temporary = new SurfaceBlock
        {
            Index = mesh.Blocks.Count,
            SourceSurfaceIndex = primary.SourceSurfaceIndex,
            SurfaceType = mergedType,
            Start = mesh.TriangleCount,
            Plane = refitted,
            ComponentId = primary.ComponentId,
        };
        temporary.PlaneFitGroups.AddRange(groups);
        mesh.Blocks.Add(temporary);
        int generatedVertexCount = mesh.GeneratedVertexCount;

        if (!SurfaceIngest.TryIngestOne(in precision, mesh, temporary, data))
        {
            RollbackTemporary(mesh, temporary, generatedVertexCount);
            return false;
        }
        temporary.Count = mesh.TriangleCount - temporary.Start;

        CommitTemporary(mesh, primary, secondary, temporary, mergedType, refitted, groups);
        return true;
    }

    /// <summary>
    /// Eine synthetische Lochfläche entfällt immer zugunsten einer semantischen Surface. Bei zwei
    /// Original-Surfaces gleichen Typs bleibt die frühere Eingabe-Surface bestehen; damit sind ID
    /// und die vorerst nicht ausgewerteten Attribute unabhängig von Hash-/Kandidatenreihenfolgen
    /// deterministisch. Der Blockindex dient nur für synthetische bzw. gleichrangige Restfälle.
    /// </summary>
    private static (SurfaceBlock primary, SurfaceBlock secondary) SelectSurvivor(
        SurfaceBlock first, SurfaceBlock second)
    {
        if (first.SurfaceType == SurfaceType.None && second.SurfaceType != SurfaceType.None)
            return (second, first);
        if (second.SurfaceType == SurfaceType.None && first.SurfaceType != SurfaceType.None)
            return (first, second);

        int firstSource = first.SourceSurfaceIndex >= 0 ? first.SourceSurfaceIndex : int.MaxValue;
        int secondSource = second.SourceSurfaceIndex >= 0 ? second.SourceSurfaceIndex : int.MaxValue;
        if (firstSource != secondSource)
            return firstSource < secondSource ? (first, second) : (second, first);
        return first.Index <= second.Index ? (first, second) : (second, first);
    }

    private static bool TryFitGroups(
        in Precision precision,
        SolidMesh mesh,
        List<PlaneFitGroup> groups,
        PlaneKind kind,
        in Plane primaryPlane,
        out Plane refitted)
    {
        int pointCount = 0;
        foreach (var group in groups)
            pointCount += group.OriginalPointIndices.Length + group.Vertices.Length;
        if (pointCount < 3 || groups.Count == 0)
        {
            refitted = default;
            return false;
        }

        var points = new Vector256<double>[pointCount];
        var offsets = new int[groups.Count + 1];
        int index = 0;
        for (int groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            offsets[groupIndex] = index;
            var group = groups[groupIndex];
            foreach (int original in group.OriginalPointIndices)
                points[index++] = mesh.OriginalPoints[original];
            foreach (int vertex in group.Vertices)
                points[index++] = mesh.GetSearchPoint(vertex);
        }
        offsets[^1] = index;

        if (!PlaneFit.TryGrouped(in precision, points, offsets, kind, out refitted))
            return false;
        if (kind != PlaneKind.Horizontal && refitted.NormalDot(primaryPlane) < 0)
            refitted = refitted.Flipped();
        return true;
    }

    private static bool TryBuildMergedSurfaceData(
        SolidMesh mesh,
        SurfaceBlock primary,
        SurfaceBlock secondary,
        in Plane plane,
        out SurfaceRingData data)
    {
        data = null!;
        var edgeOwners = new Dictionary<(int a, int b), List<(SurfaceBlock block, int edge)>>();
        if (!CollectEdges(mesh, primary, edgeOwners) || !CollectEdges(mesh, secondary, edgeOwners))
            return false;

        var boundaryEdges = new List<(SurfaceBlock block, int edge)>();
        foreach (var owners in edgeOwners.Values)
        {
            if (owners.Count == 1)
            {
                boundaryEdges.Add(owners[0]);
                continue;
            }
            if (owners.Count != 2 || owners[0].block == owners[1].block)
                return false;
            // Genau eine Kante beider Teilflächen: gemeinsame Naht, fällt vollständig weg.
        }
        if (boundaryEdges.Count < 3)
            return false;

        var byOrigin = new Dictionary<int, (SurfaceBlock block, int edge)>(boundaryEdges.Count);
        foreach (var item in boundaryEdges)
            if (!byOrigin.TryAdd(mesh.OriginVertex(item.edge), item))
                return false;

        var visited = new BitSet(mesh.TriangleCount * 3);
        var exteriors = new List<RingInfo>();
        var interiors = new List<RingInfo>();
        foreach (var start in boundaryEdges)
        {
            if (visited.Contains(start.edge)) continue;
            var vertices = new List<int>();
            var originals = new List<int>();
            var points = new List<Vector128<double>>();
            var current = start;
            int startVertex = mesh.OriginVertex(start.edge);
            int guard = boundaryEdges.Count + 1;
            while (guard-- > 0 && !visited.Contains(current.edge))
            {
                visited.Set(current.edge);
                int vertex = mesh.OriginVertex(current.edge);
                vertices.Add(vertex);
                int original = mesh.GetOriginalPointIndex(current.block, vertex);
                if (original < 0) original = mesh.GetOriginalPointIndex(primary, vertex);
                if (original < 0) original = mesh.GetOriginalPointIndex(secondary, vertex);
                originals.Add(original);
                points.Add(plane.ProjectToLocal(original >= 0
                    ? mesh.OriginalPoints[original]
                    : mesh.GetSearchPoint(vertex)));
                int destination = mesh.DestVertex(current.edge);
                if (destination == startVertex) break;
                if (!byOrigin.TryGetValue(destination, out current))
                    return false;
            }
            if (vertices.Count < 3 || mesh.DestVertex(current.edge) != startVertex)
                return false;

            double signedArea = SignedArea(points);
            if (Math.Abs(signedArea) <= 1e-20)
                return false;
            var info = new RingInfo(
                new VertexRing([.. vertices], [.. originals]), [.. points], Math.Abs(signedArea));
            if (signedArea > 0) exteriors.Add(info); else interiors.Add(info);
        }
        if (visited.Count != boundaryEdges.Count || exteriors.Count == 0)
            return false;

        exteriors.Sort(static (a, b) => b.AbsoluteArea.CompareTo(a.AbsoluteArea));
        var holesByExterior = new List<VertexRing>[exteriors.Count];
        for (int i = 0; i < holesByExterior.Length; i++) holesByExterior[i] = [];
        foreach (var hole in interiors)
        {
            int owner = -1;
            double ownerArea = double.MaxValue;
            var sample = hole.Points[0];
            for (int i = 0; i < exteriors.Count; i++)
            {
                if (exteriors[i].AbsoluteArea >= ownerArea || !PointInRing(exteriors[i].Points, sample))
                    continue;
                owner = i;
                ownerArea = exteriors[i].AbsoluteArea;
            }
            if (owner < 0) return false;
            holesByExterior[owner].Add(hole.Ring);
        }

        var polygons = new SurfacePolygonData[exteriors.Count];
        for (int i = 0; i < polygons.Length; i++)
            polygons[i] = new SurfacePolygonData(exteriors[i].Ring, [.. holesByExterior[i]]);
        data = new SurfaceRingData(plane, polygons);
        return true;
    }

    private static bool CollectEdges(
        SolidMesh mesh,
        SurfaceBlock block,
        Dictionary<(int a, int b), List<(SurfaceBlock block, int edge)>> owners)
    {
        foreach (int start in block.BoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring))
                return false;
            foreach (int edge in ring)
            {
                int a = mesh.OriginVertex(edge), b = mesh.DestVertex(edge);
                var key = a < b ? (a, b) : (b, a);
                if (!owners.TryGetValue(key, out var list)) owners[key] = list = [];
                list.Add((block, edge));
            }
        }
        return true;
    }

    private static double SignedArea(List<Vector128<double>> points)
    {
        double area = 0;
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

    private static void CommitTemporary(
        SolidMesh mesh,
        SurfaceBlock primary,
        SurfaceBlock secondary,
        SurfaceBlock temporary,
        SurfaceType mergedType,
        in Plane plane,
        List<PlaneFitGroup> groups)
    {
        bool fullyStitched = primary.FullyStitched && secondary.FullyStitched;
        foreach (int triangle in primary.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);
        foreach (int triangle in secondary.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);

        primary.BoundaryRingStarts.Clear();
        primary.ExteriorBoundaryRingStarts.Clear();
        primary.InteriorBoundaryRingStarts.Clear();
        primary.OriginalPointOfVertex.Clear();
        primary.PlaneFitGroups.Clear();

        foreach (int triangle in temporary.TriangleIndices.ToArray())
            mesh.ReassignTriangleSurface(triangle, primary.Index);
        primary.BoundaryRingStarts.AddRange(temporary.BoundaryRingStarts);
        primary.ExteriorBoundaryRingStarts.AddRange(temporary.ExteriorBoundaryRingStarts);
        primary.InteriorBoundaryRingStarts.AddRange(temporary.InteriorBoundaryRingStarts);
        foreach (var item in temporary.OriginalPointOfVertex)
            primary.OriginalPointOfVertex.Add(item.Key, item.Value);
        primary.PlaneFitGroups.AddRange(groups);
        primary.SurfaceType = mergedType;
        primary.Plane = plane;
        primary.Start = temporary.Start;
        primary.Count = temporary.Count;
        primary.FullyStitched = fullyStitched;

        secondary.BoundaryRingStarts.Clear();
        secondary.ExteriorBoundaryRingStarts.Clear();
        secondary.InteriorBoundaryRingStarts.Clear();
        secondary.OriginalPointOfVertex.Clear();
        secondary.PlaneFitGroups.Clear();
        secondary.Count = 0;
        secondary.FullyStitched = false;

        mesh.Blocks.RemoveAt(temporary.Index);
    }

    private static void RollbackTemporary(
        SolidMesh mesh, SurfaceBlock temporary, int generatedVertexCount)
    {
        foreach (int triangle in temporary.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);
        mesh.Blocks.RemoveAt(temporary.Index);
        mesh.TruncateGeneratedVertices(generatedVertexCount);
    }

    private static bool TypesCompatible(SurfaceType first, SurfaceType second, out SurfaceType merged)
    {
        if (first == second) merged = first;
        else if (first == SurfaceType.None) merged = second;
        else if (second == SurfaceType.None) merged = first;
        else
        {
            merged = SurfaceType.None;
            return false;
        }
        return true;
    }
}

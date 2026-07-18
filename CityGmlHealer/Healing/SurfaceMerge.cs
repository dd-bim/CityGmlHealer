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
///
/// Ein erfolgreicher CDT-Aufbau des temporären Union-Blocks beweist allein noch nicht, dass die neue
/// Fläche weiterhin exakt zu unveränderten Nachbarflächen passt: die Snap-Rounding-Konfliktauflösung
/// beim Constrainen (<see cref="SolidMesh.TryConstrainSegmentSnapped"/>) kann in seltenen Fällen einen
/// neuen, geometrisch fast deckungsgleichen Vertex statt eines bereits vorhandenen echten Solid-
/// Eckpunkts einfügen und dabei dessen ursprüngliche Randkanten verwaisen lassen (beobachtet bei
/// Wall-Wall-Merges mit einer gemeinsamen Hüftkante). Deshalb prüft <see cref="TryMergePair"/> vor dem
/// endgültigen Commit per Probe-<see cref="Stitching.TryStitchAll"/>, ob das gesamte Solid nach dem
/// Austausch weiterhin lückenlos bleibt, und verwirft den Merge sonst vollständig.
/// </summary>
public static class SurfaceMerge
{
    private readonly record struct CandidatePair(int First, int Second);

    public static void MergeCoplanarNeighbors(in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        while (true)
        {
            bool mergedAny = false;
            foreach (var candidate in CollectCandidatePairs(mesh))
            {
                if (!TryMergePair(in precision, mesh, candidate, log))
                    continue;
                mergedAny = true;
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
        in Precision precision, SolidMesh mesh, CandidatePair candidate, HealingLog? log)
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
        if (!TryBuildUnionSurfaceData(mesh, primary, secondary, refitted, out var data))
            return false;

        var temporary = new SurfaceBlock
        {
            Index = mesh.Blocks.Count,
            SourceSurfaceIndex = primary.SourceSurfaceIndex,
            // Nur uebernehmen, wenn beide Teilflaechen ohnehin aus demselben BuildingPart stammen --
            // sonst -1 (kein Tie-Break-Vorteil fuer die Union), siehe SurfaceBlock.OriginBuildingPartIndex.
            OriginBuildingPartIndex = primary.OriginBuildingPartIndex == secondary.OriginBuildingPartIndex
                ? primary.OriginBuildingPartIndex : -1,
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

        // Sicherheitsnetz (Nutzer-Invariante 9, "vor dem Commit vollstaendig validieren"): der CDT-
        // Erfolg von TryIngestOne allein beweist nur, dass die neue Union-Flaeche in sich trianguliert
        // werden konnte -- nicht, dass sie weiterhin exakt zu den unveraenderten Nachbarflaechen
        // (dritte Blöcke) passt. Ein Probe-Stitching mit primary/secondary vorübergehend aus dem
        // Randindex ausgeblendet (temporary steht bereits stellvertretend dafuer) deckt eine
        // fehlerhafte Union aus, bevor sie echte Dreiecke loescht -- ansonsten bliebe eine defekte
        // Randkante bis zur spaeteren CollinearCleanup-Endvalidierung unbemerkt und wuerde dort
        // faelschlich der falschen Phase zugeschrieben.
        if (!TryVerifyMergeKeepsMeshStitched(mesh, primary, secondary))
        {
            RollbackTemporary(mesh, temporary, generatedVertexCount);
            return false;
        }

        CommitTemporary(mesh, primary, secondary, temporary, mergedType, refitted, groups);
        // Heilungsdokumentation: der Export uebersetzt das in RE_S_MERGED an der ueberlebenden
        // Surface (Quellindizes sind stabil, anders als Blockindizes; -1 = synthetisches Loch).
        log?.SurfaceMerges.Add((primary.SourceSurfaceIndex, secondary.SourceSurfaceIndex));
        return true;
    }

    private static bool TryVerifyMergeKeepsMeshStitched(
        SolidMesh mesh, SurfaceBlock primary, SurfaceBlock secondary)
    {
        int[] primaryBoundary = [.. primary.BoundaryRingStarts];
        int[] primaryExterior = [.. primary.ExteriorBoundaryRingStarts];
        int[] primaryInterior = [.. primary.InteriorBoundaryRingStarts];
        int[] secondaryBoundary = [.. secondary.BoundaryRingStarts];
        int[] secondaryExterior = [.. secondary.ExteriorBoundaryRingStarts];
        int[] secondaryInterior = [.. secondary.InteriorBoundaryRingStarts];

        primary.BoundaryRingStarts.Clear();
        primary.ExteriorBoundaryRingStarts.Clear();
        primary.InteriorBoundaryRingStarts.Clear();
        secondary.BoundaryRingStarts.Clear();
        secondary.ExteriorBoundaryRingStarts.Clear();
        secondary.InteriorBoundaryRingStarts.Clear();

        bool verified;
        try
        {
            verified = Stitching.TryStitchAll(mesh, out var openHalfEdges) && openHalfEdges.Count == 0;
        }
        finally
        {
            primary.BoundaryRingStarts.AddRange(primaryBoundary);
            primary.ExteriorBoundaryRingStarts.AddRange(primaryExterior);
            primary.InteriorBoundaryRingStarts.AddRange(primaryInterior);
            secondary.BoundaryRingStarts.AddRange(secondaryBoundary);
            secondary.ExteriorBoundaryRingStarts.AddRange(secondaryExterior);
            secondary.InteriorBoundaryRingStarts.AddRange(secondaryInterior);
        }
        return verified;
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

    /// <summary>
    /// Übergibt bewusst ALLE gerichteten Randconstraints beider Teilflächen an die temporäre CDT.
    /// Gemeinsame Nähte liegen gegensinnig vor und heben ihren Winding-Übergang auf; Überlappungen
    /// erhalten |W| &gt; 1 und bleiben Teil der Union. Eine vorweggenommene manuelle Randvereinigung
    /// würde genau diese Heilungsinformation verlieren.
    /// </summary>
    private static bool TryBuildUnionSurfaceData(
        SolidMesh mesh,
        SurfaceBlock primary,
        SurfaceBlock secondary,
        in Plane plane,
        out SurfaceRingData data)
    {
        data = null!;
        Plane targetPlane = plane;
        var polygons = new List<SurfacePolygonData>(
            primary.BoundaryRingStarts.Count + secondary.BoundaryRingStarts.Count);
        if (!AddBlockRings(primary) || !AddBlockRings(secondary) || polygons.Count == 0)
            return false;
        data = new SurfaceRingData(targetPlane, [.. polygons], primary.SurfaceType);
        return true;

        bool AddBlockRings(SurfaceBlock block)
        {
            bool reverse = block.Plane.NormalDot(targetPlane) < 0;
            foreach (int start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges)
                    || ringEdges.Length < 3)
                    return false;

                var vertices = new int[ringEdges.Length];
                var originals = new int[ringEdges.Length];
                for (int i = 0; i < ringEdges.Length; i++)
                {
                    int sourceIndex = reverse ? ringEdges.Length - 1 - i : i;
                    int edge = ringEdges[sourceIndex];
                    int vertex = reverse ? mesh.DestVertex(edge) : mesh.OriginVertex(edge);
                    vertices[i] = vertex;
                    int original = mesh.GetOriginalPointIndex(block, vertex);
                    if (original < 0) original = mesh.GetOriginalPointIndex(primary, vertex);
                    if (original < 0) original = mesh.GetOriginalPointIndex(secondary, vertex);
                    originals[i] = original;
                }
                polygons.Add(new SurfacePolygonData(new VertexRing(vertices, originals), []));
            }
            return true;
        }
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
        primary.OriginBuildingPartIndex = temporary.OriginBuildingPartIndex;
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

    /// <summary>Auch von <see cref="CoplanarUnion"/> genutzt (gleiche Verschmelzungsregel, dort für
    /// N statt 2 Flächen).</summary>
    internal static bool TypesCompatible(SurfaceType first, SurfaceType second, out SurfaceType merged)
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

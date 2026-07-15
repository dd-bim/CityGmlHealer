using CityGmlElements.Elements;

using CityGmlGeometry;

using CityGmlHealer.Grid;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Healing;

internal readonly record struct SurfaceIngestFailure(
    string Reason, int ElementIndex = -1, int VertexA = -1, int VertexB = -1);

/// <summary>
/// Phase 2: jede Fläche unabhängig in <see cref="SolidMesh"/> einfügen (unconstrained Delaunay-
/// Triangulation + Ring-Kanten als Constraints, siehe <see cref="SolidMesh.InsertPoint"/> /
/// <see cref="SolidMesh.TryConstrainSegmentSnapped"/>). JEDER Fehlschlag (Punkt nicht einfügbar, Kante
/// nicht constrainbar) bricht die Heilung dieses BuildingParts sauber ab, statt still mit einer
/// korrupten Randkontur weiterzumachen -- ein fehlgeschlagener Punkt/eine fehlgeschlagene Kante lässt
/// die betroffene Fläche sonst mit einer Randkontur zurück, die nicht mehr exakt zu ihren Nachbarn
/// passt (führt zu scheinbar riesigen "Löchern" beim Stitching, die in Wirklichkeit keine sind).
/// </summary>
public static class SurfaceIngest
{
    public static bool TryIngestAll(
        in Precision precision,
        SolidMesh mesh,
        BuildingPart buildingPart,
        SurfaceRingData?[] perSurfaceRings)
        => TryIngestAll(in precision, mesh, buildingPart, perSurfaceRings, out _, out _);

    internal static bool TryIngestAll(
        in Precision precision,
        SolidMesh mesh,
        BuildingPart buildingPart,
        SurfaceRingData?[] perSurfaceRings,
        out int failedSurfaceIndex,
        out SurfaceIngestFailure failure)
    {
        failedSurfaceIndex = -1;
        failure = default;
        var surfaces = buildingPart.Surfaces;
        for (int si = 0; si < surfaces.Length; si++)
        {
            if (perSurfaceRings[si] is not { } data)
                continue;

            var block = new SurfaceBlock
            {
                Index = mesh.Blocks.Count,
                SourceSurfaceIndex = si,
                SurfaceType = surfaces[si].SurfaceType,
                Start = mesh.TriangleCount,
                Plane = data.Plane,
            };
            AddFitGroup(block, data);
            mesh.Blocks.Add(block);

            if (!TryIngestOne(in precision, mesh, block, data, out failure))
            {
                failedSurfaceIndex = si;
                return false;
            }
            block.Count = mesh.TriangleCount - block.Start;
        }

        return true;
    }

    /// <summary>
    /// Auch für synthetische, beim Lochschluss erzeugte Surfaces genutzt. Der Block muss zu diesem
    /// Zeitpunkt leer sein: keine Dreiecke und keine <see cref="SurfaceBlock.BoundaryRingStarts"/>.
    /// </summary>
    internal static bool TryIngestOne(in Precision precision, SolidMesh mesh, SurfaceBlock block, SurfaceRingData data)
        => TryIngestOne(in precision, mesh, block, data, out _);

    private static bool TryIngestOne(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, SurfaceRingData data,
        out SurfaceIngestFailure failure)
    {
        failure = default;
        var plane = data.Plane;

        // Alle Ring-Punkte (Außenring + Löcher) EINMAL sammeln, 2D projizieren, Bounding-Box bilden.
        var globalIndices = new List<int>();
        var originalIndices = new List<int>();
        foreach (var polygon in data.Polygons)
        {
            AddRing(polygon.Exterior);
            foreach (var hole in polygon.Holes)
                AddRing(hole);
        }

        void AddRing(VertexRing ring)
        {
            globalIndices.AddRange(ring.Vertices);
            originalIndices.AddRange(ring.OriginalPointIndices);
        }

        if (globalIndices.Count < 3)
        {
            failure = new("too-few-ring-points");
            return false;
        }

        var local2d = new Vector128<double>[globalIndices.Count];
        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        for (int i = 0; i < globalIndices.Count; i++)
        {
            int original = originalIndices[i];
            var point = original >= 0 ? mesh.OriginalPoints[original] : mesh.GetSearchPoint(globalIndices[i]);
            var p2d = plane.ProjectToLocal(point);
            local2d[i] = p2d;
            min = Vector128.Min(min, p2d);
            max = Vector128.Max(max, p2d);
        }

        if (!FixedGrid.TryDetermine(in precision, min, max, out var grid))
        {
            failure = new("grid-unavailable");
            return false;
        }

        // Keine zweite Deduplizierung: gleiche globale IDs werden nur einmal trianguliert. Treffen
        // verschiedene globale IDs auf dieselbe Rasterkoordinate, darf hier nicht heimlich
        // "erster gewinnt" gelten; das waere eine zweite, auf 2D-Projektion beruhende Identitaet.
        var gridOwner = new Dictionary<(long, long), int>(globalIndices.Count);
        var gridOfVertex = new Dictionary<int, Vector128<long>>(globalIndices.Count);
        var seenGlobal = new BitSet(mesh.VertexCount);
        var uniqueGlobal = new List<int>(globalIndices.Count);
        var uniqueGridPoints = new List<Vector128<long>>(globalIndices.Count);
        for (int i = 0; i < globalIndices.Count; i++)
        {
            int global = globalIndices[i];
            int original = originalIndices[i];
            if (original >= 0) block.OriginalPointOfVertex.TryAdd(global, original);
            var g = grid.ToGrid(local2d[i]);
            if (seenGlobal.IsSet(global))
            {
                if (gridOfVertex[global] != g)
                {
                    failure = new("vertex-grid-inconsistent", ElementIndex: global);
                    return false;
                }
                continue;
            }
            var key = (g.GetElement(0), g.GetElement(1));
            if (gridOwner.TryGetValue(key, out int existing) && existing != global)
            {
                failure = new("grid-coordinate-collision", ElementIndex: global,
                    VertexA: existing, VertexB: global);
                return false;
            }
            gridOwner[key] = global;
            gridOfVertex[global] = g;
            seenGlobal.Set(global);
            uniqueGlobal.Add(global);
            uniqueGridPoints.Add(g);
        }

        if (uniqueGlobal.Count < 3)
        {
            failure = new("too-few-unique-vertices");
            return false;
        }

        // Ersten nicht-kollinearen dritten Punkt suchen, CCW-Reihenfolge herstellen.
        int nonCollinear = -1;
        int detSign = 0;
        for (int i = 2; i < uniqueGridPoints.Count; i++)
        {
            detSign = DeterminantSign(uniqueGridPoints[0], uniqueGridPoints[1], uniqueGridPoints[i]);
            if (detSign != 0) { nonCollinear = i; break; }
        }
        if (nonCollinear < 0)
        {
            failure = new("all-points-collinear");
            return false;
        }

        if (nonCollinear != 2)
        {
            (uniqueGlobal[2], uniqueGlobal[nonCollinear]) = (uniqueGlobal[nonCollinear], uniqueGlobal[2]);
            (uniqueGridPoints[2], uniqueGridPoints[nonCollinear]) = (uniqueGridPoints[nonCollinear], uniqueGridPoints[2]);
        }
        if (detSign < 0)
        {
            (uniqueGlobal[0], uniqueGlobal[1]) = (uniqueGlobal[1], uniqueGlobal[0]);
            (uniqueGridPoints[0], uniqueGridPoints[1]) = (uniqueGridPoints[1], uniqueGridPoints[0]);
        }

        mesh.BeginInsertionSession(block.Index, plane, grid);
        for (int i = 0; i < uniqueGlobal.Count; i++)
            mesh.RegisterGridPoint(uniqueGlobal[i], uniqueGridPoints[i]);

        mesh.BuildInitialTriangle(uniqueGlobal[0], uniqueGlobal[1], uniqueGlobal[2]);
        for (int i = 3; i < uniqueGlobal.Count; i++)
        {
            if (!mesh.InsertPoint(uniqueGlobal[i]))
            {
                failure = new("point-insertion-failed", ElementIndex: i,
                    VertexA: uniqueGlobal[i]);
                return false;
            }
        }

        // Ring-Kanten als Constraints einfuegen (Phase 1: sanftes Flippen, Phase 2: Snap-Rounding-
        // Steinerpunkt bei echtem Kantenschnitt -- siehe SolidMesh.Constrain). Ring-Punkte werden dabei
        // Constraints verwenden unveraendert die globalen virtuellen Vertex-IDs.
        foreach (var polygon in data.Polygons)
        {
            if (!TryConstrainRing(mesh, polygon.Exterior, out failure))
                return false;
            foreach (var hole in polygon.Holes)
                if (!TryConstrainRing(mesh, hole, out failure))
                    return false;
        }

        return TryClassifyAndBuildGhosts(mesh, block, data, out failure);
    }

    private static bool TryConstrainRing(
        SolidMesh mesh, VertexRing ring, out SurfaceIngestFailure failure)
    {
        failure = default;
        int ringLength = ring.Vertices.Length;
        for (int i = 0; i < ringLength; i++)
        {
            int a = ring.Vertices[i];
            int b = ring.Vertices[(i + 1) % ringLength];
            if (a != b && !mesh.TryConstrainSegmentSnapped(a, b))
            {
                failure = new("segment-constraint-failed", ElementIndex: i,
                    VertexA: a, VertexB: b);
                return false;
            }
        }
        return true;
    }

    private static void AddFitGroup(SurfaceBlock block, SurfaceRingData data)
    {
        var originals = new List<int>();
        var vertices = new List<int>();
        var seenOriginals = new HashSet<int>();
        var seenVertices = new HashSet<int>();
        void AddRing(VertexRing ring)
        {
            for (int i = 0; i < ring.Vertices.Length; i++)
            {
                int original = ring.OriginalPointIndices[i];
                if (original >= 0)
                {
                    if (seenOriginals.Add(original)) originals.Add(original);
                }
                else if (seenVertices.Add(ring.Vertices[i]))
                {
                    vertices.Add(ring.Vertices[i]);
                }
            }
        }

        foreach (var polygon in data.Polygons)
        {
            AddRing(polygon.Exterior);
            foreach (var hole in polygon.Holes) AddRing(hole);
        }
        block.PlaneFitGroups.Add(new PlaneFitGroup([.. originals], [.. vertices]));
    }

    /// <summary>
    /// Klassifiziert die fertige CDT anhand der erhaltenen Polygonhierarchie. Nur Dreiecke innerhalb
    /// eines Exterior-Rings und außerhalb seiner Interior-Ringe bleiben real. Aus jeder Real↔Void-
    /// Schnittkante wird anschließend ein expliziter Randzyklus samt Ghost-Fächer aufgebaut.
    /// </summary>
    private static bool TryClassifyAndBuildGhosts(
        SolidMesh mesh, SurfaceBlock block, SurfaceRingData data,
        out SurfaceIngestFailure failure)
    {
        failure = default;
        var kept = new BitSet(mesh.TriangleCount);
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;

            int baseEdge = triangle * 3;
            var a = mesh.GetSessionGridPoint(mesh.TriVerts[baseEdge]);
            var b = mesh.GetSessionGridPoint(mesh.TriVerts[baseEdge + 1]);
            var c = mesh.GetSessionGridPoint(mesh.TriVerts[baseEdge + 2]);
            double x = ((double)a[0] + b[0] + c[0]) / 3.0;
            double y = ((double)a[1] + b[1] + c[1]) / 3.0;
            if (IsInsideSurface(mesh, data, x, y))
                kept.Set(triangle);
        }

        if (kept.Count == 0)
        {
            failure = new("no-interior-triangles");
            return false;
        }

        var boundaryEdges = new List<int>();
        foreach (int triangle in kept)
        {
            int baseEdge = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int edge = baseEdge + corner;
                if (kept.Contains(SolidMesh.TriangleOf(mesh.Twin(edge))))
                    continue;

                // Die Klassifikationsgrenze muss auf einem zuvor eingezogenen Constraint liegen.
                // Andernfalls wären Polygonklassifikation und CDT-Topologie widersprüchlich.
                if (!mesh.IsFixed(edge) && !mesh.IsFixed(mesh.Twin(edge)))
                {
                    failure = new("unconstrained-classification-boundary",
                        ElementIndex: edge);
                    return false;
                }
                boundaryEdges.Add(edge);
            }
        }

        if (!TryBuildBoundaryRings(mesh, boundaryEdges, out var rings))
        {
            failure = new("boundary-ring-build-failed");
            return false;
        }

        block.BoundaryRingStarts.Clear();
        block.ExteriorBoundaryRingStarts.Clear();
        block.InteriorBoundaryRingStarts.Clear();
        foreach (int[] ring in rings)
        {
            int start = ring[0];
            if (SignedArea2(mesh, ring) > 0)
                block.ExteriorBoundaryRingStarts.Add(start);
            else
                block.InteriorBoundaryRingStarts.Add(start);
        }
        // Kompatible Gesamtsicht: Exterior-Ringe immer vor Interior-Ringen. Die getrennten Listen
        // sind die semantische Quelle; die kombinierte Reihenfolge wird vom aktuellen Export noch
        // für den üblichen Fall "ein Polygon je Surface" benötigt.
        block.BoundaryRingStarts.AddRange(block.ExteriorBoundaryRingStarts);
        block.BoundaryRingStarts.AddRange(block.InteriorBoundaryRingStarts);

        mesh.ReplaceDiscardedTrianglesWithGhostFans(block, kept, rings);
        return true;
    }

    private static bool IsInsideSurface(SolidMesh mesh, SurfaceRingData data, double x, double y)
    {
        foreach (var polygon in data.Polygons)
        {
            if (!IsInsideRing(mesh, polygon.Exterior, x, y))
                continue;

            bool inHole = false;
            foreach (var hole in polygon.Holes)
            {
                if (!IsInsideRing(mesh, hole, x, y))
                    continue;
                inHole = true;
                break;
            }
            if (!inHole)
                return true;
        }
        return false;
    }

    private static bool IsInsideRing(SolidMesh mesh, VertexRing ring, double x, double y)
    {
        bool inside = false;
        int previous = ring.Vertices[^1];
        var a = mesh.GetSessionGridPoint(previous);
        foreach (int vertex in ring.Vertices)
        {
            var b = mesh.GetSessionGridPoint(vertex);
            if ((a[1] > y) != (b[1] > y)
                && x < (((double)b[0] - a[0]) * (y - a[1]) / ((double)b[1] - a[1])) + a[0])
                inside = !inside;
            a = b;
        }
        return inside;
    }

    private static bool TryBuildBoundaryRings(
        SolidMesh mesh, List<int> boundaryEdges, out List<int[]> rings)
    {
        rings = [];
        var byOrigin = new Dictionary<int, int>(boundaryEdges.Count);
        foreach (int edge in boundaryEdges)
        {
            if (!byOrigin.TryAdd(mesh.OriginVertex(edge), edge))
                return false;
        }

        var visited = new BitSet(mesh.TriangleCount * 3);
        foreach (int start in boundaryEdges)
        {
            if (visited.Contains(start))
                continue;

            var ring = new List<int>();
            int current = start;
            int guard = boundaryEdges.Count + 1;
            while (guard-- > 0 && !visited.Contains(current))
            {
                visited.Set(current);
                ring.Add(current);
                int destination = mesh.DestVertex(current);
                if (destination == mesh.OriginVertex(start))
                    break;
                if (!byOrigin.TryGetValue(destination, out current))
                    return false;
            }

            if (ring.Count < 3 || mesh.DestVertex(ring[^1]) != mesh.OriginVertex(start))
                return false;
            rings.Add([.. ring]);
        }
        return rings.Count > 0 && visited.Count == boundaryEdges.Count;
    }

    private static Int128 SignedArea2(SolidMesh mesh, int[] ring)
    {
        Int128 area = 0;
        foreach (int edge in ring)
        {
            var a = mesh.GetSessionGridPoint(mesh.OriginVertex(edge));
            var b = mesh.GetSessionGridPoint(mesh.DestVertex(edge));
            area += ((Int128)a[0] * b[1]) - ((Int128)b[0] * a[1]);
        }
        return area;
    }
}

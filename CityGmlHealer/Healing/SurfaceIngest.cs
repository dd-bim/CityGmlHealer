using CityGmlElements.Elements;

using CityGmlGeometry;

using CityGmlHealer.Grid;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Healing;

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
    {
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
            mesh.Blocks.Add(block);

            if (!TryIngestOne(in precision, mesh, block, data))
                return false;
            block.Count = mesh.TriangleCount - block.Start;
        }

        return true;
    }

    /// <summary>
    /// Auch von <see cref="OverlapResolution"/> genutzt, um einen Host-Block nach dem Hineinstanzen
    /// eines neuen Lochrings komplett neu zu triangulieren (Block muss zu diesem Zeitpunkt bereits
    /// leer sein: keine Dreiecke, keine <see cref="SurfaceBlock.BoundaryRingStarts"/>).
    /// </summary>
    internal static bool TryIngestOne(in Precision precision, SolidMesh mesh, SurfaceBlock block, SurfaceRingData data)
    {
        var plane = data.Plane;

        // Alle Ring-Punkte (Außenring + Löcher) EINMAL sammeln, 2D projizieren, Bounding-Box bilden.
        var globalIndices = new List<int>();
        var originalIndices = new List<int>();
        foreach (var ring in data.Rings)
        {
            globalIndices.AddRange(ring.Vertices);
            originalIndices.AddRange(ring.OriginalPointIndices);
        }

        if (globalIndices.Count < 3)
            return false;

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
            return false;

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
                if (gridOfVertex[global] != g) return false;
                continue;
            }
            var key = (g.GetElement(0), g.GetElement(1));
            if (gridOwner.TryGetValue(key, out int existing) && existing != global)
                return false;
            gridOwner[key] = global;
            gridOfVertex[global] = g;
            seenGlobal.Set(global);
            uniqueGlobal.Add(global);
            uniqueGridPoints.Add(g);
        }

        if (uniqueGlobal.Count < 3)
            return false;

        // Ersten nicht-kollinearen dritten Punkt suchen, CCW-Reihenfolge herstellen.
        int nonCollinear = -1;
        int detSign = 0;
        for (int i = 2; i < uniqueGridPoints.Count; i++)
        {
            detSign = DeterminantSign(uniqueGridPoints[0], uniqueGridPoints[1], uniqueGridPoints[i]);
            if (detSign != 0) { nonCollinear = i; break; }
        }
        if (nonCollinear < 0)
            return false;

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
                return false;
        }

        // Ring-Kanten als Constraints einfuegen (Phase 1: sanftes Flippen, Phase 2: Snap-Rounding-
        // Steinerpunkt bei echtem Kantenschnitt -- siehe SolidMesh.Constrain). Ring-Punkte werden dabei
        // Constraints verwenden unveraendert die globalen virtuellen Vertex-IDs.
        foreach (var ring in data.Rings)
        {
            int ringLength = ring.Vertices.Length;
            int firstFixedHalfEdge = -1;
            for (int i = 0; i < ringLength; i++)
            {
                int gA = ring.Vertices[i];
                int gB = ring.Vertices[(i + 1) % ringLength];
                if (gA == gB)
                    continue;

                if (!mesh.TryConstrainSegmentSnapped(gA, gB))
                    return false;
                if (firstFixedHalfEdge < 0)
                    firstFixedHalfEdge = mesh.FindFixedEdge(gA, gB);
            }

            if (firstFixedHalfEdge >= 0)
                block.BoundaryRingStarts.Add(firstFixedHalfEdge);
        }

        return true;
    }
}

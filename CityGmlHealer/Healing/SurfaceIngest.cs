using CityGmlElements.Elements;

using CityGmlGeometry;

using CityGmlHealer.Grid;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Healing;

internal readonly record struct SurfaceIngestFailure(
    HealingFailureReason Reason, int ElementIndex = -1, VertexId VertexA = default, VertexId VertexB = default);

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
        Building building,
        SurfaceRingData?[] perSurfaceRings)
        => TryIngestAll(in precision, mesh, building, perSurfaceRings, out _, out _);

    /// <summary>
    /// <paramref name="perSurfaceRings"/> ist über einen GLOBALEN, Building-weiten Flächenindex
    /// adressiert (<see cref="Building.BuildingPartSurfaceOffsets"/>), ebenso wie
    /// <paramref name="failedSurfaceIndex"/> im Fehlerfall -- die Rückübersetzung auf
    /// (Teil, lokaler Index) für die Diagnose passiert zentral in <see cref="Healer"/>.
    /// </summary>
    internal static bool TryIngestAll(
        in Precision precision,
        SolidMesh mesh,
        Building building,
        SurfaceRingData?[] perSurfaceRings,
        out int failedSurfaceIndex,
        out SurfaceIngestFailure failure)
    {
        failedSurfaceIndex = -1;
        failure = default;
        var surfaceOffsets = building.BuildingPartSurfaceOffsets();
        for (int partIndex = 0; partIndex < building.BuildingParts.Length; partIndex++)
        {
            var surfaces = building.BuildingParts[partIndex].Surfaces;
            int globalSurfaceBase = surfaceOffsets[partIndex];
            for (int localSurfaceIndex = 0; localSurfaceIndex < surfaces.Length; localSurfaceIndex++)
            {
                int si = globalSurfaceBase + localSurfaceIndex;
                if (perSurfaceRings[si] is not { } data)
                    continue;

                var block = new SurfaceBlock
                {
                    Index = new BlockId(mesh.Blocks.Count),
                    SourceSurfaceIndex = si,
                    OriginBuildingPartIndex = partIndex,
                    SurfaceType = data.EffectiveSurfaceType,
                    Start = new TriangleId(mesh.TriangleCount),
                    Plane = data.Plane,
                    ReclassifiedFromRoof = data.EffectiveSurfaceType != surfaces[localSurfaceIndex].SurfaceType,
                };
                AddFitGroup(block, data);
                mesh.Blocks.Add(block);
                int generatedVertexCount = mesh.GeneratedVertexCount;

                if (!TryIngestOne(in precision, mesh, block, data, out failure))
                {
                    if (failure.Reason is HealingFailureReason.TooFewUniqueVertices or HealingFailureReason.AllPointsCollinear
                        or HealingFailureReason.EmptyWindingSurface)
                    {
                        RollbackEmptyBlock(mesh, block, generatedVertexCount);
                        continue;
                    }
                    failedSurfaceIndex = si;
                    return false;
                }
                block.Count = mesh.TriangleCount - block.Start.Value;
                SplitDisconnectedPatches(mesh, block);
            }
        }

        return true;
    }

    /// <summary>
    /// Auch für synthetische, beim Lochschluss erzeugte Surfaces genutzt. Der Block muss zu diesem
    /// Zeitpunkt leer sein: keine Dreiecke und keine <see cref="SurfaceBlock.BoundaryRingStarts"/>.
    /// </summary>
    internal static bool TryIngestOne(in Precision precision, SolidMesh mesh, SurfaceBlock block, SurfaceRingData data)
        => TryIngestOne(in precision, mesh, block, data, out _);

    internal static bool TryIngestOne(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, SurfaceRingData data,
        out SurfaceIngestFailure failure)
    {
        failure = default;
        var plane = data.Plane;

        // Alle Ring-Punkte (Außenring + Löcher) EINMAL sammeln, 2D projizieren, Bounding-Box bilden.
        var globalIndices = new List<VertexId>();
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
            failure = new(HealingFailureReason.TooFewRingPoints);
            return false;
        }

        // Pro virtueller Vertex-ID wird innerhalb dieser Surface genau EINE unveränderte
        // Originalkoordinate als 2D-Realisierung verwendet. Weitere Mitglieder derselben globalen
        // Deduplizierungsgruppe sind Plane-Fit-Beobachtungen, aber keine zweite geometrische Lage
        // derselben virtuellen ID. Die erste Ringvorkommnis ist deterministisch und wird nicht
        // gemittelt.
        var seenGlobal = new BitSet(mesh.VertexCount);
        var uniqueGlobal = new List<VertexId>(globalIndices.Count);
        var uniqueLocal = new List<Vector128<double>>(globalIndices.Count);
        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        for (int i = 0; i < globalIndices.Count; i++)
        {
            var global = globalIndices[i];
            int original = originalIndices[i];
            if (original >= 0)
                block.OriginalPointOfVertex.TryAdd(global, new PointIndex(original));
            if (!seenGlobal.Add(global))
                continue;
            var point = original >= 0 ? mesh.OriginalPoints[original] : mesh.GetSearchPoint(global);
            var p2d = plane.ProjectToLocal(point);
            uniqueGlobal.Add(global);
            uniqueLocal.Add(p2d);
            min = Vector128.Min(min, p2d);
            max = Vector128.Max(max, p2d);
        }

        if (uniqueGlobal.Count < 3)
        {
            failure = new(HealingFailureReason.TooFewUniqueVertices);
            return false;
        }

        if (!FixedGrid.TryDetermine(in precision, min, max, out var grid))
        {
            failure = new(HealingFailureReason.GridUnavailable);
            return false;
        }

        // Keine zweite Deduplizierung: Treffen VERSCHIEDENE globale IDs auf dieselbe 2D-
        // Rasterkoordinate, bleibt das ein echter Konflikt. Mehrere Originalpunkte EINER virtuellen
        // ID wurden dagegen oben bereits absichtlich auf deren Surface-Realisierung reduziert.
        var gridOwner = new Dictionary<(long, long), VertexId>(uniqueGlobal.Count);
        var uniqueGridPoints = new List<Vector128<long>>(uniqueGlobal.Count);
        for (int i = 0; i < uniqueGlobal.Count; i++)
        {
            var global = uniqueGlobal[i];
            var g = grid.ToGrid(uniqueLocal[i]);
            var key = (g.GetElement(0), g.GetElement(1));
            if (gridOwner.TryGetValue(key, out var existing) && existing != global)
            {
                failure = new(HealingFailureReason.GridCoordinateCollision, ElementIndex: global.Value,
                    VertexA: existing, VertexB: global);
                return false;
            }
            gridOwner[key] = global;
            uniqueGridPoints.Add(g);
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
            failure = new(HealingFailureReason.AllPointsCollinear);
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
                failure = new(HealingFailureReason.PointInsertionFailed, ElementIndex: i,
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

        return TryClassifyAndBuildGhosts(mesh, block, out failure);
    }

    private static bool TryConstrainRing(
        SolidMesh mesh, VertexRing ring, out SurfaceIngestFailure failure)
    {
        failure = default;
        int ringLength = ring.Vertices.Length;
        for (int i = 0; i < ringLength; i++)
        {
            var a = ring.Vertices[i];
            var b = ring.Vertices[(i + 1) % ringLength];
            if (a != b && !mesh.TryConstrainSegmentSnapped(a, b))
            {
                failure = new(HealingFailureReason.SegmentConstraintFailed, ElementIndex: i,
                    VertexA: a, VertexB: b);
                return false;
            }
        }
        return true;
    }

    private static void AddFitGroup(SurfaceBlock block, SurfaceRingData data)
    {
        var originals = new List<PointIndex>();
        var vertices = new List<VertexId>();
        var seenOriginals = new HashSet<int>();
        var seenVertices = new HashSet<VertexId>();
        void AddRing(VertexRing ring)
        {
            for (int i = 0; i < ring.Vertices.Length; i++)
            {
                int original = ring.OriginalPointIndices[i];
                if (original >= 0)
                {
                    if (seenOriginals.Add(original)) originals.Add(new PointIndex(original));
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
    /// Klassifiziert die fertige CDT ausschließlich aus den GERICHTETEN Constraint-Kanten. Von allen
    /// äußeren Ghost-Dreiecken wird Winding 0 propagiert; beim Überqueren einer gerichteten Fixed-
    /// Kante ändert sich die Zahl um ±1. Damit sind XML-Rollen, Ringorientierungsfehler,
    /// Selbstüberschneidungen und Überlappungen keine Vorbedingungen mehr: real bleibt exakt W != 0.
    /// Aus jeder Real↔Void-Schnittkante wird anschließend ein expliziter Randzyklus samt Ghost-Fächer.
    /// </summary>
    private static bool TryClassifyAndBuildGhosts(
        SolidMesh mesh, SurfaceBlock block, out SurfaceIngestFailure failure)
    {
        failure = default;
        var winding = ClassifyByWinding(mesh, block);
        var kept = new BitSet(mesh.TriangleCount);
        foreach (var triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            if (winding[triangle] != 0)
                kept.Set(triangle);
        }

        if (kept.Count == 0)
        {
            failure = new(HealingFailureReason.EmptyWindingSurface);
            return false;
        }

        var boundaryEdges = new List<HalfEdgeId>();
        foreach (int triangleValue in kept)
        {
            var triangle = new TriangleId(triangleValue);
            for (int corner = 0; corner < 3; corner++)
            {
                var edge = triangle.Edge(corner);
                if (kept.Contains(SolidMesh.TriangleOf(mesh.Twin(edge))))
                    continue;

                // Die Klassifikationsgrenze muss auf einem zuvor eingezogenen Constraint liegen.
                // Andernfalls wären Polygonklassifikation und CDT-Topologie widersprüchlich.
                if (!mesh.IsFixed(edge) && !mesh.IsFixed(mesh.Twin(edge)))
                {
                    failure = new(HealingFailureReason.UnconstrainedClassificationBoundary,
                        ElementIndex: edge.Value);
                    return false;
                }
                boundaryEdges.Add(edge);
            }
        }

        if (!TryBuildBoundaryRings(mesh, boundaryEdges, out var rings))
        {
            failure = new(HealingFailureReason.BoundaryRingBuildFailed);
            return false;
        }

        block.BoundaryRingStarts.Clear();
        block.ExteriorBoundaryRingStarts.Clear();
        block.InteriorBoundaryRingStarts.Clear();
        foreach (var ring in rings)
        {
            var start = ring[0];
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

    private static int[] ClassifyByWinding(SolidMesh mesh, SurfaceBlock block)
    {
        int triangleCount = mesh.TriangleCount;
        var winding = new int[triangleCount];
        var nextWinding = new int[triangleCount];
        Array.Fill(winding, int.MinValue);
        Array.Fill(nextWinding, int.MinValue);

        var finalized = new BitSet(triangleCount);
        var nextLevelSet = new BitSet(triangleCount);
        var currentLevel = new List<TriangleId>();
        var nextLevel = new List<TriangleId>();
        var touched = new List<TriangleId>();
        var flood = new Queue<TriangleId>();

        foreach (var triangle in block.TriangleIndices)
        {
            if (!mesh.IsGhostTriangle(triangle))
                continue;
            winding[triangle] = 0;
            currentLevel.Add(triangle);
        }

        while (currentLevel.Count > 0)
        {
            nextLevelSet.Clear();
            nextLevel.Clear();

            foreach (var seed in currentLevel)
            {
                if (!finalized.Add(seed))
                    continue;

                flood.Clear();
                flood.Enqueue(seed);
                while (flood.TryDequeue(out var triangle))
                {
                    int currentWinding = winding[triangle];
                    for (int corner = 0; corner < 3; corner++)
                    {
                        var edge = triangle.Edge(corner);
                        var twin = mesh.Twin(edge);
                        var neighbor = SolidMesh.TriangleOf(twin);
                        if (!BelongsToBlock(mesh, block, neighbor) || finalized.Contains(neighbor))
                            continue;

                        int delta = 0;
                        if (mesh.IsFixed(edge)) delta--;
                        if (mesh.IsFixed(twin)) delta++;
                        if (delta == 0)
                        {
                            winding[neighbor] = currentWinding;
                            finalized.Set(neighbor);
                            flood.Enqueue(neighbor);
                            continue;
                        }

                        int target = currentWinding + delta;
                        int pending = nextWinding[neighbor];
                        if (pending == int.MinValue)
                        {
                            nextWinding[neighbor] = target;
                            touched.Add(neighbor);
                            if (nextLevelSet.Add(neighbor))
                                nextLevel.Add(neighbor);
                        }
                        else if (Math.Abs(target) > Math.Abs(pending))
                        {
                            nextWinding[neighbor] = target;
                        }
                    }
                }
            }

            currentLevel.Clear();
            foreach (var triangle in nextLevel)
            {
                if (finalized.Contains(triangle))
                    continue;
                winding[triangle] = nextWinding[triangle];
                currentLevel.Add(triangle);
            }
            foreach (var triangle in touched)
                nextWinding[triangle] = int.MinValue;
            touched.Clear();
        }

        return winding;
    }

    private static bool BelongsToBlock(SolidMesh mesh, SurfaceBlock block, TriangleId triangle)
        => (uint)triangle.Value < (uint)mesh.TriSurface.Count
            && mesh.TriSurface[triangle] == block.Index.Value
            && !mesh.DeletedTriangles.Contains(triangle);

    private static bool TryBuildBoundaryRings(
        SolidMesh mesh, List<HalfEdgeId> boundaryEdges, out List<HalfEdgeId[]> rings)
    {
        rings = [];
        var remaining = new BitSet(mesh.TriangleCount * 3);
        foreach (var edge in boundaryEdges) remaining.Set(edge);
        var visited = new BitSet(mesh.TriangleCount * 3);
        foreach (var start in boundaryEdges)
        {
            if (visited.Contains(start))
                continue;

            var ring = new List<HalfEdgeId>();
            var current = start;
            int guard = boundaryEdges.Count + 1;
            while (guard-- > 0 && !visited.Contains(current))
            {
                visited.Set(current);
                remaining.Unset(current);
                ring.Add(current);
                var destination = mesh.DestVertex(current);
                if (destination == mesh.OriginVertex(start))
                    break;

                var breakEdge = mesh.Twin(current);
                var next = mesh.Twin(SolidMesh.PrevInTriangle(breakEdge));
                while (next != breakEdge && !remaining.Contains(next))
                    next = mesh.Twin(SolidMesh.PrevInTriangle(next));
                if (next == breakEdge)
                    return false;
                current = next;
            }

            if (ring.Count < 3 || mesh.DestVertex(ring[^1]) != mesh.OriginVertex(start))
                return false;
            rings.Add([.. ring]);
        }
        return rings.Count > 0 && visited.Count == boundaryEdges.Count;
    }

    private static void RollbackEmptyBlock(
        SolidMesh mesh, SurfaceBlock block, int generatedVertexCount)
    {
        foreach (var triangle in block.TriangleIndices.ToArray())
            mesh.DeleteTriangle(triangle);
        mesh.Blocks.RemoveAt(block.Index);
        mesh.TruncateGeneratedVertices(generatedVertexCount);
    }

    /// <summary>
    /// Eine semantische CityGML-Surface darf mehrere getrennte Polygone enthalten. Für Stitching
    /// sind das jedoch unabhängige Patches: Sie können zu verschiedenen Solids gehören oder relativ
    /// zur gemeinsamen Fit-Ebene unterschiedliche Flip-Paritäten benötigen. Jeder Zusammenhang
    /// erhält daher einen eigenen SurfaceBlock mit demselben SourceSurfaceIndex; der Export führt
    /// diese Patches innerhalb eines Ausgabe-Solids wieder semantisch zusammen.
    /// </summary>
    private static void SplitDisconnectedPatches(SolidMesh mesh, SurfaceBlock block)
    {
        var componentOfTriangle = new int[mesh.TriangleCount];
        Array.Fill(componentOfTriangle, -1);
        var components = new List<List<TriangleId>>();
        var queue = new Queue<TriangleId>();

        foreach (var seed in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(seed) || componentOfTriangle[seed] >= 0)
                continue;
            int component = components.Count;
            var triangles = new List<TriangleId>();
            components.Add(triangles);
            componentOfTriangle[seed] = component;
            queue.Enqueue(seed);
            while (queue.TryDequeue(out var triangle))
            {
                triangles.Add(triangle);
                for (int corner = 0; corner < 3; corner++)
                {
                    var neighbor = SolidMesh.TriangleOf(mesh.Twin(triangle.Edge(corner)));
                    if ((uint)neighbor.Value >= (uint)componentOfTriangle.Length
                        || componentOfTriangle[neighbor] >= 0
                        || mesh.TriSurface[neighbor] != block.Index.Value
                        || mesh.IsGhostTriangle(neighbor))
                        continue;
                    componentOfTriangle[neighbor] = component;
                    queue.Enqueue(neighbor);
                }
            }
        }

        // Ein einzelner Rand-Ring (Aussenrand, Loch-Rand oder ein Ring, der denselben Vertex zweimal
        // beruehrt -- fachlich alle derselbe Fall, siehe CLAUDE.md "Stitching und Orientierung") kann
        // ueber mehrere der oben rein ueber reale Kanten-Adjazenz erkannten Komponenten hinweglaufen,
        // wenn sich zwei Dreiecksgruppen nur an EINEM Vertex beruehren (Sanduhr-Form). Ein Split an
        // dieser Stelle wuerde den Ring zerreissen: sein Startdreieck bliebe beim urspruenglichen
        // Block, waehrend spaeter besuchte Dreiecke derselben Ringkette einem neuen Patch zugeschlagen
        // wuerden (Nutzer-Fund, reproduziert an TestFehler-Gebaeude DESNALK0q5003Jki, Block 9). Jede
        // Komponente, die ein gemeinsamer Ring beruehrt, muss deshalb VOR dem Split wieder vereinigt
        // werden -- der Ring-Walk ist an dieser Stelle noch unveraendert gueltig, da noch keine
        // Eigentuemer-Umhaengung stattgefunden hat.
        if (components.Count > 1)
            MergeComponentsSharingARing(mesh, block, componentOfTriangle, components);

        if (components.Count <= 1)
            return;

        var blocks = new SurfaceBlock[components.Count];
        blocks[0] = block;
        for (int component = 1; component < components.Count; component++)
        {
            var patch = new SurfaceBlock
            {
                Index = new BlockId(mesh.Blocks.Count),
                SourceSurfaceIndex = block.SourceSurfaceIndex,
                OriginBuildingPartIndex = block.OriginBuildingPartIndex,
                SurfaceType = block.SurfaceType,
                Start = new TriangleId(components[component].Min(static t => t.Value)),
                Plane = block.Plane,
                ReclassifiedFromRoof = block.ReclassifiedFromRoof,
            };
            foreach (var item in block.OriginalPointOfVertex)
                patch.OriginalPointOfVertex.Add(item.Key, item.Value);
            patch.PlaneFitGroups.AddRange(block.PlaneFitGroups);
            mesh.Blocks.Add(patch);
            blocks[component] = patch;
        }

        // Ringstarts gehören über ihr reales Startdreieck eindeutig zu einer Komponente.
        DistributeRingStarts(block.BoundaryRingStarts,
            static patch => patch.BoundaryRingStarts);
        DistributeRingStarts(block.ExteriorBoundaryRingStarts,
            static patch => patch.ExteriorBoundaryRingStarts);
        DistributeRingStarts(block.InteriorBoundaryRingStarts,
            static patch => patch.InteriorBoundaryRingStarts);

        // Reale Dreiecke und die an ihren Randkanten hängenden Ghost-Dreiecke gemeinsam umhängen.
        for (int component = 1; component < components.Count; component++)
        {
            var patch = blocks[component];
            var movedGhosts = new BitSet(mesh.TriangleCount);
            foreach (var triangle in components[component])
            {
                for (int corner = 0; corner < 3; corner++)
                {
                    var neighbor = SolidMesh.TriangleOf(mesh.Twin(triangle.Edge(corner)));
                    if (mesh.IsGhostTriangle(neighbor))
                        movedGhosts.Set(neighbor);
                }
                mesh.ReassignTriangleSurface(triangle, patch.Index);
            }
            foreach (int ghost in movedGhosts)
                mesh.ReassignTriangleSurface(new TriangleId(ghost), patch.Index);
            patch.Count = patch.TriangleIndices.Count;
        }
        block.Count = block.TriangleIndices.Count;

        void DistributeRingStarts(
            List<HalfEdgeId> source,
            Func<SurfaceBlock, List<HalfEdgeId>> destination)
        {
            var starts = source.ToArray();
            source.Clear();
            foreach (var start in starts)
            {
                int component = componentOfTriangle[SolidMesh.TriangleOf(start)];
                if ((uint)component >= (uint)blocks.Length)
                    throw new InvalidOperationException("Boundary ring has no real Winding component.");
                destination(blocks[component]).Add(start);
            }
        }
    }

    /// <summary>
    /// Vereinigt Komponenten, die ein und derselbe Randkette (Aussenrand, Loch-Rand oder ein Ring,
    /// der denselben Vertex zweimal beruehrt -- fachlich immer derselbe Fall) beruehrt, BEVOR
    /// <see cref="SplitDisconnectedPatches"/> sie eigenstaendigen Bloecken zuschlaegt. Ohne diesen
    /// Schritt bliebe das Startdreieck eines Rings beim urspruenglichen Block, waehrend spaeter
    /// besuchte Dreieck derselben Ringkette einem neuen Patch zugeschlagen wuerden -- der Ring waere
    /// danach ueber zwei Bloecke verteilt und fuer keinen von beiden mehr vollstaendig ablaufbar
    /// (Nutzer-Fund, reproduziert an <c>DESNALK0q5003Jki</c>, Block 9: Ringstart 408 beruehrt Vertex 14
    /// zweimal, an nicht benachbarten Ringpositionen, deren Dreiecke rein ueber Kanten-Adjazenz in
    /// zwei "getrennte" Komponenten fallen).
    /// </summary>
    private static void MergeComponentsSharingARing(
        SolidMesh mesh, SurfaceBlock block, int[] componentOfTriangle, List<List<TriangleId>> components)
    {
        var parent = new int[components.Count];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b)
        {
            a = Find(a); b = Find(b);
            if (a != b) parent[b] = a;
        }

        foreach (var start in block.BoundaryRingStarts)
        {
            var current = start;
            int firstComponent = componentOfTriangle[SolidMesh.TriangleOf(current)];
            int guard = block.TriangleIndices.Count + 2;
            do
            {
                Union(firstComponent, componentOfTriangle[SolidMesh.TriangleOf(current)]);
                if (guard-- <= 0) break;
                current = mesh.NextBoundaryHalfEdge(current);
            } while (current != start);
        }

        var oldToNew = new int[components.Count];
        var rootToNewIndex = new Dictionary<int, int>();
        var merged = new List<List<TriangleId>>();
        for (int i = 0; i < components.Count; i++)
        {
            int root = Find(i);
            if (!rootToNewIndex.TryGetValue(root, out int newIndex))
            {
                newIndex = merged.Count;
                rootToNewIndex[root] = newIndex;
                merged.Add([]);
            }
            oldToNew[i] = newIndex;
            merged[newIndex].AddRange(components[i]);
        }

        if (merged.Count == components.Count)
            return;

        for (int triangle = 0; triangle < componentOfTriangle.Length; triangle++)
        {
            int old = componentOfTriangle[triangle];
            if (old >= 0)
                componentOfTriangle[triangle] = oldToNew[old];
        }

        components.Clear();
        components.AddRange(merged);
    }

    private static Int128 SignedArea2(SolidMesh mesh, HalfEdgeId[] ring)
    {
        Int128 area = 0;
        foreach (var edge in ring)
        {
            var a = mesh.GetSessionGridPoint(mesh.OriginVertex(edge));
            var b = mesh.GetSessionGridPoint(mesh.DestVertex(edge));
            area += ((Int128)a[0] * b[1]) - ((Int128)b[0] * a[1]);
        }
        return area;
    }
}

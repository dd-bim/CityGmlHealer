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
/// <b>Koplanarität ohne Normalen-Zwang:</b> Der Joint-Fit behält das Outlier-Budget (Default 1/3;
/// Dreiecke 0) für Ausreißer. 
/// Wir vermeiden Firstdach-Falschmerges indem wir die gemeinsamen Naht-Vertices aus den Fit-Gruppen entfernen, 
/// sofern genügend andere Punkte für einen Fit übrig bleiben. Ein Merge wird nur akzeptiert, 
/// wenn alle Naht-Vertices innerhalb der Toleranz auf der gefitteten Ebene liegen.
/// Danach wird die endgültige Ebene mit allen Vertices erneut gefittet, um die Naht-Vertices in der endgültigen Ebene zu berücksichtigen.
/// Reine Dieder-/Normalen-Tests entfallen bewusst: bei Sliver-Flächen ist die Normale unzuverlässig.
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
public static partial class SurfaceMerge
{
    private readonly record struct CandidatePair(int First, int Second);

    public static void MergeCoplanarNeighbors(in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        while (true)
        {
            bool mergedAny = false;
            // Kandidaten sind nach CandidatePriority sortiert (None→Wall zuerst, dann Wall-Wall, …).
            foreach (var candidate in CollectCandidatePairs(mesh))
            {
                if (!TryMergePair(in precision, mesh, candidate, log))
                    continue;
                mergedAny = true;
                break; // Halbkanten nach der Neu-Triangulation komplett neu bestimmen.
            }

            if (!mergedAny)
                break;
        }

        // Zweiter Pass: koplanare Vertikal-Walls, die sich am Rand berühren (auch ohne
        // bereits gepaarte Fixed-Naht), zusammenziehen — reduziert doppelte Extrusions-Ebenen im CR.
        ConsolidateCoplanarWalls(in precision, mesh, log);
    }

    /// <summary>
    /// Merged Wall-Wall-Paare derselben Solid-Komponente, wenn beide Vertikalebenen koplanar sind und
    /// mindestens zwei Randvertices teilen. Nutzen die bestehenden Fit-/Naht-Pfade von
    /// <see cref="TryMergePair"/>; zusaetzlich erlaubt <see cref="JointPlaneContainsSharedSeam"/> bei
    /// Wall-Wall gemeinsame Randvertices ohne Fixed-Naht.
    /// </summary>
    public static void ConsolidateCoplanarWalls(in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        while (true)
        {
            bool mergedAny = false;
            foreach (var candidate in CollectCoplanarWallPairs(mesh, in precision))
            {
                if (!TryMergePair(in precision, mesh, candidate, log))
                    continue;
                mergedAny = true;
                break;
            }
            if (!mergedAny)
                return;
        }
    }

    /// <summary>
    /// Wall-Paare: gleiche Komponente, koplanare Vertikalebenen, ≥2 gemeinsame Randvertices.
    /// </summary>
    private static List<CandidatePair> CollectCoplanarWallPairs(SolidMesh mesh, in Precision precision)
    {
        var walls = new List<int>();
        for (int i = 0; i < mesh.Blocks.Count; i++)
        {
            var b = mesh.Blocks[i];
            if (b.SurfaceType != SurfaceType.Wall || b.TriangleIndices.Count == 0 || b.ComponentId < 0)
                continue;
            walls.Add(i);
        }

        var unique = new HashSet<(int first, int second)>();
        for (int i = 0; i < walls.Count; i++)
        {
            var a = mesh.Blocks[walls[i]];
            for (int j = i + 1; j < walls.Count; j++)
            {
                var b = mesh.Blocks[walls[j]];
                if (a.ComponentId != b.ComponentId)
                    continue;
                if (!AreCoplanarVerticalWalls(in precision, a, b))
                    continue;
                if (CountSharedBoundaryVertices(mesh, a, b) < 2)
                    continue;
                int first = Math.Min(a.Index, b.Index);
                int second = Math.Max(a.Index, b.Index);
                unique.Add((first, second));
            }
        }

        var result = new List<CandidatePair>(unique.Count);
        foreach (var (first, second) in unique.OrderBy(static p => p.first).ThenBy(static p => p.second))
            result.Add(new CandidatePair(first, second));
        return result;
    }

    private static bool AreCoplanarVerticalWalls(in Precision precision, SurfaceBlock a, SurfaceBlock b)
    {
        // Beide sollten vertikal sein; |n·n| und Abstand der Origins.
        // Bewusst enger als PlaneThreshold: ein Wall-Wall-Merge mit dm/cm-Offset erzeugt
        // export-seitig non-planare Polygone (SV maxOffset ≈ 0,87 mm bei decimals=3),
        // siehe TestKlein g4s/iMM (RE_S_MERGED → solid-surface-not-planar).
        double dot = Math.Abs(a.Plane.NormalDot(b.Plane));
        if (dot < 0.995)
            return false;
        double dist = Math.Abs(b.Plane.DistanceToPoint(a.Plane.Origin));
        return dist <= WallMergeMaxResidual(in precision);
    }

    /// <summary>
    /// Max. Punktabstand zur Joint-Vertikalebene vor einem Wall-Wall-Merge.
    /// Unter SV-Toleranz bleibt Spielraum für CR-Mehrebenen-Snap, aber cm-Offset-Merges entfallen.
    /// </summary>
    private static double WallMergeMaxResidual(in Precision precision)
        => HealingTolerances.WallMergeMaxResidual(in precision);

    private static int CountSharedBoundaryVertices(SolidMesh mesh, SurfaceBlock a, SurfaceBlock b)
    {
        var vertsA = CollectBoundaryVertices(mesh, a);
        if (vertsA.Count == 0)
            return 0;
        int shared = 0;
        foreach (var v in CollectBoundaryVertices(mesh, b))
            if (vertsA.Contains(v))
                shared++;
        return shared;
    }

    /// <summary>
    /// Zero-Outlier-Vertikal-Fit über alle Union-Suchpunkte; lehnt den Merge ab, wenn max.
    /// Residuum > <see cref="WallMergeMaxResidual"/>. Ersetzt <paramref name="plane"/> bei Erfolg.
    /// </summary>
    private static bool TryRefineWallUnionPlane(
        in Precision precision,
        SolidMesh mesh,
        SurfaceBlock primary,
        SurfaceBlock secondary,
        ref Plane plane)
    {
        var seen = new BitSet(mesh.VertexCount);
        // Typische Wall-Paare: wenige Dutzend Vertices — fester Scratch reicht.
        Span<Vector256<double>> scratch = stackalloc Vector256<double>[256];
        int count = 0;
        if (!AppendBlockSearchPoints(mesh, primary, seen, scratch, ref count)
            || !AppendBlockSearchPoints(mesh, secondary, seen, scratch, ref count)
            || count < 3)
            return false;

        var points = scratch[..count];
        var indices = new BitSet();
        for (int i = 0; i < count; i++)
            indices.Add(i);

        // Kein Outlier-Budget: jeder Punkt muss auf die Joint-Ebene.
        var strict = new Precision(
            precision.Decimals, precision.PointThreshold, precision.PlaneThreshold,
            maxPlaneOutlierRatio: 0.0);

        Plane fitted;
        if (!PlaneFit.TryVertical(in strict, points, indices, out fitted))
        {
            // Notfalls erzwingen (nur Richtung), Residuum prüfen wir explizit.
            var force = new Precision(
                precision.Decimals, precision.PointThreshold, planeThreshold: 1e6,
                maxPlaneOutlierRatio: 0.0);
            if (!PlaneFit.TryVertical(in force, points, indices, out fitted))
                return false;
        }

        if (plane.Normal != default && fitted.NormalDot(plane) < 0)
            fitted = fitted.Flipped();

        double maxRes = 0;
        for (int i = 0; i < count; i++)
            maxRes = Math.Max(maxRes, Math.Abs(fitted.DistanceToPoint(points[i])));

        if (maxRes > WallMergeMaxResidual(in precision))
            return false;

        plane = fitted;
        return true;
    }

    private static bool AppendBlockSearchPoints(
        SolidMesh mesh,
        SurfaceBlock block,
        BitSet seen,
        Span<Vector256<double>> scratch,
        ref int count)
    {
        foreach (var triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            for (int c = 0; c < 3; c++)
            {
                var v = new VertexId(mesh.TriVerts[triangle.Edge(c)]);
                if (v == VertexId.Ghost || !seen.Add(v))
                    continue;
                if (count >= scratch.Length)
                    return count >= 3;
                scratch[count++] = mesh.GetSearchPoint(v);
            }
        }
        return true;
    }

    private static HashSet<VertexId> CollectBoundaryVertices(SolidMesh mesh, SurfaceBlock block)
    {
        var set = new HashSet<VertexId>();
        foreach (var start in block.BoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges))
                continue;
            foreach (var edge in ringEdges)
                set.Add(mesh.OriginVertex(edge));
        }
        return set;
    }

    /// <summary>Sammelt ausschließlich durch eine exakt gepaarte Fixed-Kante direkte Nachbarn.</summary>
    private static List<CandidatePair> CollectCandidatePairs(SolidMesh mesh)
    {
        var owners = new Dictionary<(VertexId a, VertexId b), List<BlockId>>();
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0) continue;
            foreach (var triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle)) continue;
                for (int corner = 0; corner < 3; corner++)
                {
                    var edge = triangle.Edge(corner);
                    if (!mesh.IsFixed(edge)) continue;
                    var a = mesh.OriginVertex(edge); var b = mesh.DestVertex(edge);
                    var key = a.Value < b.Value ? (a, b) : (b, a);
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
            int first = Math.Min(list[0].Value, list[1].Value);
            int second = Math.Max(list[0].Value, list[1].Value);
            if (mesh.Blocks[first].ComponentId == mesh.Blocks[second].ComponentId)
                unique.Add((first, second));
        }

        // Domäne: None-Patches (Lochschluss) zuerst in Wall/Ground ziehen, bevor ein zufälliger
        // Roof-Nachbar sie absorbiert; Wall-Wall vor Roof-Roof, damit Fassaden konsolidieren.
        var result = new List<CandidatePair>(unique.Count);
        foreach (var (first, second) in unique
            .OrderByDescending(pair => CandidatePriority(mesh.Blocks[pair.first].SurfaceType,
                mesh.Blocks[pair.second].SurfaceType))
            .ThenBy(static pair => pair.first)
            .ThenBy(static pair => pair.second))
            result.Add(new CandidatePair(first, second));
        return result;
    }

    /// <summary>
    /// Höher = früher mergen. <see cref="SurfaceType.None"/>+Wall vor None+Roof; Wall-Wall vor Roof-Roof.
    /// </summary>
    private static int CandidatePriority(SurfaceType first, SurfaceType second)
    {
        if (first == SurfaceType.None && second != SurfaceType.None)
            return NoneMergePriority(second);
        if (second == SurfaceType.None && first != SurfaceType.None)
            return NoneMergePriority(first);
        if (first == second)
        {
            return first switch
            {
                SurfaceType.Wall => 80,
                SurfaceType.Ground => 70,
                SurfaceType.Roof => 50,
                SurfaceType.None => 20,
                _ => 10,
            };
        }
        return 0;
    }

    private static int NoneMergePriority(SurfaceType semantic)
        => semantic switch
        {
            SurfaceType.Wall => 100,
            SurfaceType.Ground => 90,
            SurfaceType.Roof => 60,
            _ => 30,
        };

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

        bool wallWall = mergedType == SurfaceType.Wall
            && first.SurfaceType == SurfaceType.Wall
            && second.SurfaceType == SurfaceType.Wall;

        // Entscheide Fit-Kind (bei coplanar Walls bevorzugen wir Vertical)
        bool coplanarWalls = wallWall && AreCoplanarVerticalWalls(in precision, primary, secondary);
        var effectiveKind = coplanarWalls ? PlaneKind.Vertical : kind;

        // Sammle Vertices der gemeinsamen Nahtkante(n) beider Teilflächen.
        var boundaryA = CollectBoundaryVertices(mesh, primary);
        var boundaryB = CollectBoundaryVertices(mesh, secondary);
        var sharedSeam = new HashSet<VertexId>(boundaryA);
        sharedSeam.IntersectWith(boundaryB);

        Plane refitted;

        // Wir entfernen die gemeinsamen Naht-Vertices aus den Gruppen, um einen Fit ohne diese Punkte zu erzwingen, sofern genügend Punkte für ein Fit übrig bleiben. 
        // Dies verhindert, dass die nicht-Naht-Vertices als Outlier verworfen werden und ein Falsch-Merge (z.B an einem Dachgiebel) entsteht.
        var filteredGroups = BuildGroupsExcludingShared(mesh, primary, secondary, groups, sharedSeam);
        var numPoints = filteredGroups.Sum(x => x.OriginalPointIndices.Length + x.Vertices.Length);
        if (numPoints >= 3)
        {
            if (TryFitGroups(in precision, mesh, filteredGroups, effectiveKind, primary.Plane, out var planeWithoutSeam))
            {
                // Prüfe, ob ALLE Nahtpunkte ebenfalls innerhalb der Toleranz auf dieser Ebene liegen
                foreach (var seamVertex in sharedSeam)
                {
                    var p = mesh.GetSearchPoint(seamVertex);
                    if (Math.Abs(planeWithoutSeam.DistanceToPoint(p)) > precision.PlaneThreshold)
                    {
                        return false; // Ein einziger Knickpunkt reicht aus -> Abbruch
                    }
                }
            }
            else
            {
                return false; 
            }
        }
        // Wenn weniger als 3 nicht-Naht-Vertices übrig bleiben, bzw. der Fit ohne Naht-Vertices erfolgreich war, fitten wir mit allen Vertices.
        if (!TryFitGroups(in precision, mesh, groups, effectiveKind, primary.Plane, out refitted))
        {
            return false;
        }   

        // Nachgelagerte Wand-Optimierung
        if (wallWall && !TryRefineWallUnionPlane(in precision, mesh, primary, secondary, ref refitted))
        {
            return false;
        }

        if (!TryBuildUnionSurfaceData(mesh, primary, secondary, refitted, out var data))
            return false;

        using var transaction = mesh.BeginBlockTransaction();
        var temporary = new SurfaceBlock
        {
            Index = new BlockId(mesh.Blocks.Count),
            SourceSurfaceIndex = primary.SourceSurfaceIndex,
            // Nur uebernehmen, wenn beide Teilflaechen ohnehin aus demselben BuildingPart stammen --
            // sonst -1 (kein Tie-Break-Vorteil fuer die Union), siehe SurfaceBlock.OriginBuildingPartIndex.
            OriginBuildingPartIndex = primary.OriginBuildingPartIndex == secondary.OriginBuildingPartIndex
                ? primary.OriginBuildingPartIndex : -1,
            SurfaceType = mergedType,
            Start = new TriangleId(mesh.TriangleCount),
            Plane = refitted,
            ComponentId = primary.ComponentId,
        };
        temporary.PlaneFitGroups.AddRange(groups);
        mesh.Blocks.Add(temporary);

        if (!SurfaceIngest.TryIngestOne(in precision, mesh, temporary, data))
            return false;
        temporary.Count = mesh.TriangleCount - temporary.Start.Value;

        // Sicherheitsnetz (Nutzer-Invariante 9, "vor dem Commit vollstaendig validieren"): der CDT-
        // Erfolg von TryIngestOne allein beweist nur, dass die neue Union-Flaeche in sich trianguliert
        // werden konnte -- nicht, dass sie weiterhin exakt zu den unveraenderten Nachbarflaechen
        // (dritte Blöcke) passt. Ein Probe-Stitching mit primary/secondary vorübergehend aus dem
        // Randindex ausgeblendet (temporary steht bereits stellvertretend dafuer) deckt eine
        // fehlerhafte Union aus, bevor sie echte Dreiecke loescht -- ansonsten bliebe eine defekte
        // Randkante bis zur spaeteren CollinearCleanup-Endvalidierung unbemerkt und wuerde dort
        // faelschlich der falschen Phase zugeschrieben.
        if (!TryVerifyMergeKeepsMeshStitched(mesh, primary, secondary))
            return false;

        CommitTemporary(mesh, primary, secondary, temporary, mergedType, refitted, groups);
        transaction.Commit();
        // Heilungsdokumentation: der Export uebersetzt das in RE_S_MERGED an der ueberlebenden
        // Surface (Quellindizes sind stabil, anders als Blockindizes; -1 = synthetisches Loch).
        if (primary.SourceSurfaceIndex != secondary.SourceSurfaceIndex)
            log?.SurfaceMerges.Add((primary.SourceSurfaceIndex, secondary.SourceSurfaceIndex));
        return true;
    }

    // --- Helper: Gruppen ohne gemeinsame Naht-Vertices ---
    private static List<PlaneFitGroup> BuildGroupsExcludingShared(
        SolidMesh mesh,
        SurfaceBlock primary,
        SurfaceBlock secondary,
        List<PlaneFitGroup> groups,
        HashSet<VertexId> sharedSeam)
    {
        var result = new List<PlaneFitGroup>(groups.Count);
    
        // Hilfsfunktion: ist ein OriginalPoint durch ein shared-Vertex repräsentiert?
        bool IsOriginalPointFromShared(PointIndex p)
        {
            foreach (var kv in primary.OriginalPointOfVertex)
                if (kv.Value == p && sharedSeam.Contains(kv.Key)) return true;
            foreach (var kv in secondary.OriginalPointOfVertex)
                if (kv.Value == p && sharedSeam.Contains(kv.Key)) return true;
            return false;
        }
    
        foreach (var g in groups)
        {
            // filtere Vertices
            var keptVerts = new List<VertexId>(g.Vertices.Length);
            foreach (var v in g.Vertices)
                if (!sharedSeam.Contains(v)) keptVerts.Add(v);
    
            // filtere OriginalPoints
            var keptOriginals = new List<PointIndex>(g.OriginalPointIndices.Length);
            foreach (var op in g.OriginalPointIndices)
                if (!IsOriginalPointFromShared(op)) keptOriginals.Add(op);
    
            if (keptVerts.Count == 0 && keptOriginals.Count == 0)
                continue; // Gruppe komplett weggefallen
    
            result.Add(new PlaneFitGroup(keptOriginals.ToArray(), keptVerts.ToArray()));
        }
    
        return result;
    }

    private static bool TryVerifyMergeKeepsMeshStitched(
        SolidMesh mesh, SurfaceBlock primary, SurfaceBlock secondary)
    {
        HalfEdgeId[] primaryBoundary = [.. primary.BoundaryRingStarts];
        HalfEdgeId[] primaryExterior = [.. primary.ExteriorBoundaryRingStarts];
        HalfEdgeId[] primaryInterior = [.. primary.InteriorBoundaryRingStarts];
        HalfEdgeId[] secondaryBoundary = [.. secondary.BoundaryRingStarts];
        HalfEdgeId[] secondaryExterior = [.. secondary.ExteriorBoundaryRingStarts];
        HalfEdgeId[] secondaryInterior = [.. secondary.InteriorBoundaryRingStarts];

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
    /// Eine synthetische Lochfläche (<see cref="SurfaceType.None"/> oder SourceSurfaceIndex &lt; 0)
    /// entfällt zugunsten einer originalen semantischen Surface. Bei zwei Original-Surfaces gleichen
    /// Typs bleibt die frühere Eingabe-Surface bestehen; damit sind ID und Attribute deterministisch.
    /// Synthetische Wall/Ground/Roof-Fills (semantisches HoleClosing) weichen ebenfalls vor echten
    /// CityGML-Flächen desselben Typs.
    /// </summary>
    private static (SurfaceBlock primary, SurfaceBlock secondary) SelectSurvivor(
        SurfaceBlock first, SurfaceBlock second)
    {
        if (first.SurfaceType == SurfaceType.None && second.SurfaceType != SurfaceType.None)
            return (second, first);
        if (second.SurfaceType == SurfaceType.None && first.SurfaceType != SurfaceType.None)
            return (first, second);

        // Synthetischer Fill (kein CityGML-Ursprung) weicht vor Original-Surface.
        bool firstSynth = first.SourceSurfaceIndex < 0;
        bool secondSynth = second.SourceSurfaceIndex < 0;
        if (firstSynth != secondSynth)
            return firstSynth ? (second, first) : (first, second);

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
            foreach (var original in group.OriginalPointIndices)
                points[index++] = mesh.OriginalPoints[original];
            foreach (var vertex in group.Vertices)
                points[index++] = mesh.GetSearchPoint(vertex);
        }
        offsets[^1] = index;

        // Outlier-Budget aus Precision (Default 1/3; 3-Punkt-Gruppen: 0 in TryGrouped).
        if (!PlaneFit.TryGrouped(in precision, points, offsets, kind, out refitted))
            return false;
        if (kind != PlaneKind.Horizontal && refitted.NormalDot(primaryPlane) < 0)
            refitted = refitted.Flipped();
        return true;
    }

    private static bool BlockHasFixedEdge(SolidMesh mesh, SurfaceBlock block, VertexId vertexA, VertexId vertexB)
    {
        int lo = Math.Min(vertexA.Value, vertexB.Value);
        int hi = Math.Max(vertexA.Value, vertexB.Value);
        foreach (var triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            for (int corner = 0; corner < 3; corner++)
            {
                var edge = triangle.Edge(corner);
                if (!mesh.IsFixed(edge))
                    continue;
                var a = mesh.OriginVertex(edge);
                var b = mesh.DestVertex(edge);
                if (Math.Min(a.Value, b.Value) == lo && Math.Max(a.Value, b.Value) == hi)
                    return true;
            }
        }
        return false;
    }

    private static bool VertexWithinPlaneThreshold(
        SolidMesh mesh, VertexId vertex, in Plane plane, double maxDistance)
    {
        // Dieselbe Punktquelle wie der Joint-Fit für generierte/Suchpunkte.
        var point = mesh.GetSearchPoint(vertex);
        return Math.Abs(plane.DistanceToPoint(point)) <= maxDistance;
    }

    /// <summary>
    /// Übergibt bewusst ALLE gerichteten Randconstraints beider Teilflächen an die temporäre CDT.
    /// Gemeinsame Nähte liegen gegensinnig vor und heben ihren Winding-Übergang auf; Überlappungen
    /// erhalten |W| > 1 und bleiben Teil der Union. Eine vorweggenommene manuelle Randvereinigung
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
            foreach (var start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges)
                    || ringEdges.Length < 3)
                    return false;

                var vertices = new VertexId[ringEdges.Length];
                var originals = new int[ringEdges.Length];
                for (int i = 0; i < ringEdges.Length; i++)
                {
                    int sourceIndex = reverse ? ringEdges.Length - 1 - i : i;
                    var edge = ringEdges[sourceIndex];
                    var vertex = reverse ? mesh.DestVertex(edge) : mesh.OriginVertex(edge);
                    vertices[i] = vertex;
                    var original = mesh.GetOriginalPointIndex(block, vertex);
                    if (!original.HasValue) original = mesh.GetOriginalPointIndex(primary, vertex);
                    if (!original.HasValue) original = mesh.GetOriginalPointIndex(secondary, vertex);
                    originals[i] = original.Value;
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
        foreach (var triangle in primary.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);
        foreach (var triangle in secondary.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);

        primary.BoundaryRingStarts.Clear();
        primary.ExteriorBoundaryRingStarts.Clear();
        primary.InteriorBoundaryRingStarts.Clear();
        primary.OriginalPointOfVertex.Clear();
        primary.PlaneFitGroups.Clear();

        foreach (var triangle in temporary.TriangleIndices.ToArray())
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

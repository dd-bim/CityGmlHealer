using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Buffers;
using System.Runtime.Intrinsics;
using System.Threading;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 7: bestimmt genau eine bereits auf <see cref="Precision.Decimals"/> gerundete Koordinate
/// fuer jede im Mesh verwendete virtuelle Vertex-ID.
///
/// <b>Strukturelle Policy (H/V/G):</b> <see cref="SurfaceType.Wall"/> (Vertical) und
/// <see cref="SurfaceType.Ground"/> (Horizontal) werden <b>nie</b> plane-relaxiert und nie als
/// TIN/Dreiecksfragment exportiert — Ziel sind grosse planare Flaechen. Nur Roof/None duerfen
/// als letzter Ausweg gelockert und als <c>TriangulatedSurface</c> exportiert werden.
///
/// Ablauf:
/// <list type="number">
/// <item><see cref="BlockPlaneRefit"/>: Blockebenen aus aktuellen Mesh-Search-Punkten.</item>
/// <item><see cref="WallGroundLinking"/>: Extrusion/Traufe pro Fassaden-Gruppe.</item>
/// <item>Baseline/Adjustment: Mehrebenen-Snap; Fit-Walls mit hohem Residuum oder parallel
///   zu einer Extrusion entfallen; fast parallele Verticals werden kompaktiert.</item>
/// <item>Relaxation nur Roof/None, wenn Adjustment scheitert; Wall/Ground unloesbar → Fail.</item>
/// </list>
/// </summary>
public static class CoordinateRepair
{
    private const int MaxAdjustmentOuter = 4;
    private const int GridNeighborhoodRadius = 3; // ±3 Zellen um Soft-Loesung (snap-aware)
    private const int GridNeighborhoodRadiusAdjustment = 5; // Mehrebenen-Ecken: etwas groesseres Fenster
    private const double SoftPriorWeight = 1e-4;
    /// <summary>Im Adjustment etwas mehr Bewegung als Baseline (PointThreshold-Faktor).</summary>
    private const double AdjustmentMovementFactor = 2.0;

    private readonly record struct PlaneEquation(
        Vector256<double> Normal, double D, double Tolerance, PlaneKind Kind, double Weight);

    private readonly record struct GridPointKey(long X, long Y, long Z);

    private readonly record struct IncidentBlockMap(int[] Offsets, BlockId[] BlockIndices)
    {
        public int VertexCount => Offsets.Length - 1;

        public ReadOnlySpan<BlockId> GetBlocks(VertexId vertex)
            => BlockIndices.AsSpan(Offsets[vertex], Offsets[vertex + 1] - Offsets[vertex]);
    }

    public static bool TryRecalculateMultiPlanePoints(
        in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        // Pre-CR: Ebenen an aktuelle Mesh-Search-Punkte anbinden (nach Merge/Collinear),
        // bevor Extrusions-Links und Mehrebenen-Snap laufen.
        int refitCount = BlockPlaneRefit.RefitFromMesh(in precision, mesh, log);
        DebugCr($"block plane refit: {refitCount} blocks updated"
            + (log is { WallPlaneSplits.Count: > 0 }
                ? $", wall-plane-split exceptions: {log.WallPlaneSplits.Count}"
                : ""));

        // Domäne: Wall↔Ground Extrusion + optionale horizontale Wall↔Roof-Traufe
        // (nutzt die frisch gefitteten Ebenen fuer koplanare Fassaden-Gruppen).
        var (groundLinks, eavesLinks) = WallGroundLinking.LinkWalls(mesh, in precision);
        DebugCr($"wall links: ground-extrusion={groundLinks} roof-eaves={eavesLinks}");

        // Nach Extrusions-Links: leicht versetzte parallele Walls auf eine kanonische
        // Vertikalebene + gemeinsame Extrusionskante ziehen (PointThreshold-Dedup teilt
        // sonst Ecken zwischen mm/cm-versetzten Fassaden — CR vs. Export-Planaritaet).
        int unified = BlockPlaneRefit.UnifyNearlyParallelWallPlanes(in precision, mesh);
        if (unified > 0)
            DebugCr($"wall-plane-unify: {unified} blocks updated");

        if (Environment.GetEnvironmentVariable("CR_DEBUG") == "1")
            DumpWallFacadeResiduals(mesh, in precision);

        var incidentBlocks = CollectIncidentBlocks(mesh);
        var areaCache = new double[mesh.Blocks.Count];
        Array.Fill(areaCache, double.NaN);
        var failedVertices = new List<VertexId>();
        var relaxationCandidates = new BitSet(mesh.Blocks.Count);
        // Belegte Rasterzellen je Durchlauf: verhindert, dass zwei ORIGINAL verschiedene, korrekt
        // nicht global deduplizierte Vertices (Abstand > PointThreshold) unabhaengig voneinander
        // auf demselben gerundeten Punkt landen (Nutzer-Fund: SurfaceExport-Kollisionen/kollabierte
        // Dreiecke). Wird jeden Durchlauf neu geleert, da sich Ebenenzwaenge zwischen Durchlaeufen
        // aendern koennen.
        var claimedGridPoints = new Dictionary<GridPointKey, VertexId>(mesh.VertexCount);
        var resolvedThisPass = new BitSet(incidentBlocks.VertexCount);
        int relaxationGuard = mesh.Blocks.Count + 1;
        bool adjustmentAttemptedThisRelaxation = false;

        while (relaxationGuard-- > 0)
        {
            failedVertices.Clear();
            claimedGridPoints.Clear();
            resolvedThisPass.Clear();

            // Phase 1: Vertices, die OHNE jede Bewegung bereits alle Ebenen erfuellen, beanspruchen
            // ihre Rasterzelle zuerst -- sie sollen niemals einem Vertex weichen muessen, der wegen
            // eines Mehrebenen-Zwangs tatsaechlich verschoben werden muss (derselbe physische Punkt
            // waere sonst von der Bearbeitungsreihenfolge abhaengig).
            for (int vertexValue = 0; vertexValue < incidentBlocks.VertexCount; vertexValue++)
            {
                var vertex = new VertexId(vertexValue);
                var blocks = incidentBlocks.GetBlocks(vertex);
                if (blocks.IsEmpty)
                    continue;
                var stability = ClassifyStableVertex(in precision, mesh, vertex, blocks,
                    claimedGridPoints, out var resolved, out var key);
                if (stability == StableResolution.NotStable)
                    continue; // echte Mehrebenen-Korrektur noetig -- Phase 2 behandelt ihn regulaer
                if (stability == StableResolution.NeedsFullResolve
                    && !TryResolveVertex(in precision, mesh, vertex, blocks, claimedGridPoints,
                        out resolved, out key))
                    continue; // seltener Zufallsfall (z. B. Kollision mit einer anderen stabilen Zelle) -- Phase 2 behandelt ihn regulaer
                mesh.SetResolvedPoint(vertex, resolved);
                claimedGridPoints[key] = vertex;
                resolvedThisPass.Set(vertex);
            }

            // Phase 2: die restlichen Vertices (echte Mehrebenen-Korrektur noetig) respektieren die
            // bereits in Phase 1 (und untereinander) beanspruchten Zellen.
            for (int vertexValue = 0; vertexValue < incidentBlocks.VertexCount; vertexValue++)
            {
                var vertex = new VertexId(vertexValue);
                if (resolvedThisPass.Contains(vertex))
                    continue;
                var blocks = incidentBlocks.GetBlocks(vertex);
                if (blocks.IsEmpty)
                    continue;
                if (!TryResolveVertex(in precision, mesh, vertex, blocks, claimedGridPoints,
                    out var resolved, out var key))
                {
                    failedVertices.Add(vertex);
                    continue;
                }
                mesh.SetResolvedPoint(vertex, resolved);
                claimedGridPoints[key] = vertex;
            }

            if (failedVertices.Count == 0)
            {
                if (!ValidateAll(in precision, mesh, incidentBlocks))
                {
                    DebugCr("ValidateAll failed after full resolve");
                    return false;
                }
                if (!TopologyGuardNoCollapsedTriangles(in precision, mesh))
                {
                    DebugCr("TopologyGuardNoCollapsedTriangles failed");
                    return false;
                }
                RecordCoordinateShift(in precision, mesh, incidentBlocks, log);
                return true;
            }

            DebugCr($"failedVertices={failedVertices.Count} after resolve (adjustmentAttempted={adjustmentAttemptedThisRelaxation})");

            // Phase 2b: topologie-feste Ausgleichung (semantische PlaneKinds), bevor irgendeine
            // Ebene gelockert wird. Hoestens einmal pro Relaxations-Zustand.
            if (!adjustmentAttemptedThisRelaxation)
            {
                adjustmentAttemptedThisRelaxation = true;
                if (TryAdjustmentPass(in precision, mesh, incidentBlocks, failedVertices,
                    claimedGridPoints, resolvedThisPass))
                {
                    // Erneut von vorn mit denselben Constraints (ohne zusaetzliche Relaxation).
                    continue;
                }
            }

            if (!TrySelectConstraintToRelax(mesh, incidentBlocks, failedVertices,
                areaCache, relaxationCandidates, out var block))
            {
                DebugCr($"no relax candidate left; failedVertices={failedVertices.Count}");
                LogFailedVertexContext(mesh, incidentBlocks, failedVertices);
#if DEBUG
                Interlocked.Increment(ref HealerDiagnostics.CoordinateRepairFailed);
#endif
                return false;
            }
            DebugCr($"relaxing block={block.Index} type={block.SurfaceType} kind={block.Plane.Kind}");

            // Strukturelle Flaechen duerfen hier nie ankommen (siehe TrySelectConstraintToRelax).
            if (block.SurfaceType is SurfaceType.Wall or SurfaceType.Ground)
            {
                DebugCr("refusing to relax structural Wall/Ground");
#if DEBUG
                Interlocked.Increment(ref HealerDiagnostics.CoordinateRepairFailed);
#endif
                return false;
            }

            block.PlaneConstraintRelaxed = true;
            adjustmentAttemptedThisRelaxation = false;
#if DEBUG
            Interlocked.Increment(ref HealerDiagnostics.CoordinatePlaneConstraintsRelaxed);
#endif
            // Roof/None nicht-dreieckig → TIN-Export; dreieckige Roofs bleiben ein Polygon.
            if (!IsTrianglePolygon(mesh, block))
            {
                block.ExportAsTriangles = true;
#if DEBUG
                Interlocked.Increment(ref HealerDiagnostics.CoordinateSurfacesTriangulated);
#endif
            }
        }

#if DEBUG
        Interlocked.Increment(ref HealerDiagnostics.CoordinateRepairFailed);
#endif
        return false;
    }

    private static void DebugCr(string message)
    {
        if (Environment.GetEnvironmentVariable("CR_DEBUG") == "1")
            Console.WriteLine("  [CR] " + message);
    }

    /// <summary>CR_DEBUG: pro Wall Residuen zur eigenen/parallelen Extrusionsebene (Fassaden-Diagnose).</summary>
    private static void DumpWallFacadeResiduals(SolidMesh mesh, in Precision precision)
    {
        double exportTol = HealingTolerances.ExportPlanarity(in precision);
        double unifyTol = HealingTolerances.WallUnifyMaxResidual(in precision);
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType != SurfaceType.Wall || block.TriangleIndices.Count == 0)
                continue;
            var (n0, d0) = EffectivePlane(mesh, block);
            double selfRes = MaxBlockRes(mesh, block, n0, d0);
            if (selfRes <= exportTol * 2 && block.HasExtrusionGroundEdge)
                continue; // uninteressant

            DebugCr(
                $"facade wall={block.Index} src={block.SourceSurfaceIndex} comp={block.ComponentId} " +
                $"ext={block.HasExtrusionGroundEdge} selfRes={selfRes:F4} " +
                $"n=({n0[0]:F3},{n0[1]:F3})");

            foreach (var other in mesh.Blocks)
            {
                if (other.Index <= block.Index || other.SurfaceType != SurfaceType.Wall
                    || other.ComponentId != block.ComponentId || other.TriangleIndices.Count == 0)
                    continue;
                var (n1, d1) = EffectivePlane(mesh, other);
                double dot = Math.Abs(Vector256.Dot(n0, n1));
                if (dot < 0.98)
                    continue;
                double resAB = MaxBlockRes(mesh, block, n1, d1);
                double resBA = MaxBlockRes(mesh, other, n0, d0);
                int shared = CountSharedVerts(mesh, block, other);
                DebugCr(
                    $"  || wall={other.Index} src={other.SourceSurfaceIndex} ext={other.HasExtrusionGroundEdge} " +
                    $"|dot|={dot:F4} resAB={resAB:F4} resBA={resBA:F4} sharedVerts={shared} " +
                    $"unify={(resAB <= unifyTol || resBA <= unifyTol ? "yes" : "no")}");
            }
        }

        static (Vector256<double> n, double d) EffectivePlane(SolidMesh mesh, SurfaceBlock b)
        {
            if (b.HasExtrusionGroundEdge
                && WallGroundLinking.TryGetExtrusionPlane(mesh,
                    b.ExtrusionGroundVertexA, b.ExtrusionGroundVertexB,
                    out var n, out double d))
                return (n, d);
            return (b.Plane.Normal, b.Plane.D);
        }

        static double MaxBlockRes(SolidMesh mesh, SurfaceBlock block, Vector256<double> n, double d)
        {
            double max = 0;
            var seen = new BitSet(mesh.VertexCount);
            foreach (var t in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(t)) continue;
                for (int c = 0; c < 3; c++)
                {
                    var v = new VertexId(mesh.TriVerts[t.Edge(c)]);
                    if (v == VertexId.Ghost || !seen.Add(v)) continue;
                    max = Math.Max(max, Math.Abs(Vector256.Dot(n, mesh.GetSearchPoint(v)) - d));
                }
            }
            return max;
        }

        static int CountSharedVerts(SolidMesh mesh, SurfaceBlock a, SurfaceBlock b)
        {
            var set = new HashSet<VertexId>();
            foreach (var t in a.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(t)) continue;
                for (int c = 0; c < 3; c++)
                {
                    var v = new VertexId(mesh.TriVerts[t.Edge(c)]);
                    if (v != VertexId.Ghost) set.Add(v);
                }
            }
            int shared = 0;
            var seen = new BitSet(mesh.VertexCount);
            foreach (var t in b.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(t)) continue;
                for (int c = 0; c < 3; c++)
                {
                    var v = new VertexId(mesh.TriVerts[t.Edge(c)]);
                    if (v == VertexId.Ghost || !seen.Add(v)) continue;
                    if (set.Contains(v)) shared++;
                }
            }
            return shared;
        }
    }

    /// <summary>
    /// Soft-LS + Gitter-Nachbarschaft fuer alle bisher gescheiterten Vertices. Schreibt nur
    /// <see cref="SolidMesh.SetResolvedPoint"/>; Mesh-Topologie bleibt unveraendert.
    /// </summary>
    private static bool TryAdjustmentPass(
        in Precision precision,
        SolidMesh mesh,
        IncidentBlockMap incidentBlocks,
        List<VertexId> failedVertices,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        BitSet resolvedThisPass)
    {
        // Mehrere Outer-Passes: spaet geloeste Vertices koennen Zellen freigeben / blockieren.
        for (int outer = 0; outer < MaxAdjustmentOuter; outer++)
        {
            bool anyResolved = false;
            var stillFailed = new List<VertexId>(failedVertices.Count);
            foreach (var vertex in failedVertices)
            {
                if (resolvedThisPass.Contains(vertex))
                    continue;
                var blocks = incidentBlocks.GetBlocks(vertex);
                if (blocks.IsEmpty)
                    continue;
                if (TryResolveVertexWithAdjustment(in precision, mesh, vertex, blocks,
                    claimedGridPoints, out var resolved, out var key))
                {
                    mesh.SetResolvedPoint(vertex, resolved);
                    claimedGridPoints[key] = vertex;
                    resolvedThisPass.Set(vertex);
                    anyResolved = true;
                }
                else
                {
                    stillFailed.Add(vertex);
                }
            }

            failedVertices.Clear();
            failedVertices.AddRange(stillFailed);
            if (failedVertices.Count == 0)
                return true;
            if (!anyResolved)
                break;
        }
        return failedVertices.Count == 0;
    }

    /// <summary>
    /// Alle realen Dreiecksvertices werden erfasst, nicht nur Surface-Raender. Das ist fuer spaeter
    /// trianguliert exportierte Bloecke wichtig, da deren CDT auch echte Interieurvertices enthalten
    /// kann. Pro Block wird jede Vertex-ID nur einmal eingetragen.
    /// </summary>
    private static IncidentBlockMap CollectIncidentBlocks(SolidMesh mesh)
    {
        var offsets = new int[mesh.VertexCount + 1];
        var seen = new BitSet(mesh.VertexCount);
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;
            seen.Clear();
            foreach (var triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                for (int corner = 0; corner < 3; corner++)
                {
                    var vertex = new VertexId(mesh.TriVerts[triangle.Edge(corner)]);
                    if (vertex == VertexId.Ghost || !seen.Add(vertex))
                        continue;
                    offsets[vertex.Value + 1]++;
                }
            }
        }

        for (int vertex = 1; vertex < offsets.Length; vertex++)
            offsets[vertex] += offsets[vertex - 1];
        var blockIndices = new BlockId[offsets[^1]];
        var writeOffsets = offsets.AsSpan(0, mesh.VertexCount).ToArray();

        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;
            seen.Clear();
            foreach (var triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                for (int corner = 0; corner < 3; corner++)
                {
                    var vertex = new VertexId(mesh.TriVerts[triangle.Edge(corner)]);
                    if (vertex != VertexId.Ghost && seen.Add(vertex))
                        blockIndices[writeOffsets[vertex]++] = block.Index;
                }
            }
        }
        return new IncidentBlockMap(offsets, blockIndices);
    }

    private enum StableResolution
    {
        /// <summary>Der gerundete Punkt verletzt eine Ebene -- echte Mehrebenen-Korrektur nötig.</summary>
        NotStable,

        /// <summary>Das Ergebnis steht bereits fest: der nächste Rasterpunkt.</summary>
        Resolved,

        /// <summary>Stabil, aber ein Sonderfall -- nur die vollständige Suche darf entscheiden.</summary>
        NeedsFullResolve,
    }

    /// <summary>
    /// Phase-1-Einstufung: erfüllt die UNVERÄNDERTE, nur auf das Dezimalraster gerundete Position
    /// eines Vertex bereits alle anliegenden, noch verbindlichen Ebenen (exakt dieselbe
    /// Toleranzformel wie <see cref="ValidateAll"/>)? Solche Vertices brauchen keine
    /// Mehrebenen-Korrektur und sollen ihre Rasterzelle vor jedem tatsächlich verschobenen Vertex
    /// beanspruchen (siehe <see cref="TryRecalculateMultiPlanePoints"/> Phase 1).
    ///
    /// Ist der Vertex stabil, ist damit zugleich sein ERGEBNIS bekannt: der gerundete Punkt ist der
    /// nächstgelegene Rasterpunkt überhaupt, und <see cref="TryResolveFromEquations"/> bewertet
    /// Kandidaten allein nach dem Abstand zum Search-Punkt. Die vollständige Aufzählung von bis zu
    /// 175 Ebenenschnitten kann dort also nichts Näheres finden -- sie kostete gemessen mehr als die
    /// Hälfte der gesamten Phase, obwohl neunzig Prozent aller Vertices stabil sind.
    ///
    /// Der Schnellweg wird nur genommen, wo er BEWEISBAR dasselbe liefert. Jeder Sonderfall geht über
    /// <see cref="StableResolution.NeedsFullResolve"/> weiterhin den vollständigen Weg:
    /// <list type="bullet">
    /// <item>Trauf-Prior: dann beginnt die Suche nicht am Search-Punkt, und der nächste Rasterpunkt
    ///   des Search-Punkts wird unter Umständen gar nicht betrachtet.</item>
    /// <item>Koordinate exakt auf halber Rasterweite: dann ist der nächste Rasterpunkt nicht
    ///   eindeutig und der lexikographische Tie-Break der vollständigen Suche entscheidet.</item>
    /// <item>Bewegungsschranke gerissen oder Rasterzelle bereits fremd beansprucht.</item>
    /// <item>Gar keine verbindliche Ebene mehr: dort greift der eigene, ohnehin billige
    ///   Sonderweg in <see cref="TryResolveVertexCore"/>.</item>
    /// </list>
    /// </summary>
    private static StableResolution ClassifyStableVertex(
        in Precision precision,
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<BlockId> blockIndices,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        out Vector256<double> resolved,
        out GridPointKey key)
    {
        resolved = default;
        key = default;

        double quantum = precision.DecimalsThreshold;
        Span<PlaneEquation> buffer = stackalloc PlaneEquation[Math.Max(8, blockIndices.Length)];
        if (!BuildCompactedEquations(precision, mesh, vertex, blockIndices, quantum, buffer,
                out var equations))
            return StableResolution.NeedsFullResolve;

        var search = mesh.GetSearchPoint(vertex);
        double scale = double.Exp10(precision.Decimals);
        if (!TryRoundToGrid(search, scale, out var rounded, out var roundedKey))
            return StableResolution.NotStable;
        if (!SatisfiesAll(rounded, equations, quantum))
            return StableResolution.NotStable;

        if (!IsNearestGridPointUnique(search, scale))
            return StableResolution.NeedsFullResolve;
        // Ein Trauf-Prior verschiebt den SUCHSTART in Z; der volle Weg betrachtet dann unter Umstaenden
        // gar nicht mehr den naechsten Rasterpunkt des Search-Punkts. Faellt der Prior aber in
        // DIESELBE Rasterzelle, ist sein erster Kandidat genau dieser Punkt -- und damit wieder
        // beweisbar der beste. Nur ein Prior in einer anderen Zelle braucht den vollen Weg.
        if (TryGetEavesPrior(mesh, vertex, blockIndices, out var eavesPrior)
            && (!TryRoundToGrid(eavesPrior, scale, out _, out var eavesKey) || eavesKey != roundedKey))
            return StableResolution.NeedsFullResolve;

        // Dieselbe Bewegungsschranke wie TryResolveFromEquations bei movementScale = 1.
        var delta = rounded - search;
        double maxMovementSquared = Math.Max(1, Math.Min(3, equations.Length))
            * precision.PointThresholdSquared;
        if (Vector256.Dot(delta, delta) > maxMovementSquared)
            return StableResolution.NeedsFullResolve;
        if (claimedGridPoints.TryGetValue(roundedKey, out var owner) && owner != vertex)
            return StableResolution.NeedsFullResolve;

        resolved = rounded;
        key = roundedKey;
        return StableResolution.Resolved;
    }

    /// <summary>
    /// Liegt keine Koordinate exakt auf halber Rasterweite, ist der nächstgelegene Rasterpunkt
    /// eindeutig -- kein anderer Rasterpunkt hat denselben Abstand, und der lexikographische
    /// Tie-Break in <see cref="ConsiderRounded"/> kann nicht zum Zug kommen.
    /// </summary>
    private static bool IsNearestGridPointUnique(Vector256<double> point, double scale)
    {
        for (int axis = 0; axis < 3; axis++)
        {
            double scaled = point[axis] * scale;
            if (Math.Abs(scaled - Math.Round(scaled, MidpointRounding.ToEven)) == 0.5)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Weicher Trauf-Z-Prior: liegt der Vertex auf der horizontalen Wall/Roof-Kante einer Traufe,
    /// zieht der Prior den Suchstart in Z, ohne harte <see cref="SatisfiesAll"/>-Gleichung (sonst
    /// Kollision mit DOM-Roof-Ebenen). Eine einzige Definition für den vollständigen Weg und für die
    /// Phase-1-Einstufung, damit beide nicht auseinanderlaufen können.
    /// </summary>
    private static bool TryGetEavesPrior(
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<BlockId> blockIndices,
        out Vector256<double> prior)
    {
        foreach (var blockIndex in blockIndices)
        {
            var block = mesh.Blocks[blockIndex];
            if (block.SurfaceType != SurfaceType.Wall || !block.HasEavesRoofEdge)
                continue;
            if (!WallGroundLinking.VertexIsOnLinkedEdge(vertex,
                    block.EavesRoofVertexA, block.EavesRoofVertexB))
                continue;
            if (!WallGroundLinking.TryGetEavesHorizontalPlane(mesh,
                    block.EavesRoofVertexA, block.EavesRoofVertexB,
                    out _, out double eavesZ))
                continue;
            var current = mesh.GetSearchPoint(vertex);
            prior = Vector256.Create(current[0], current[1], eavesZ, 0.0);
            return true;
        }
        prior = default;
        return false;
    }

    private static bool TryResolveVertex(
        in Precision precision,
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<BlockId> blockIndices,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        out Vector256<double> resolved,
        out GridPointKey key)
        => TryResolveVertexCore(in precision, mesh, vertex, blockIndices, claimedGridPoints,
            useAdjustmentSeeds: false, out resolved, out key);

    private static bool TryResolveVertexWithAdjustment(
        in Precision precision,
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<BlockId> blockIndices,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        out Vector256<double> resolved,
        out GridPointKey key)
        => TryResolveVertexCore(in precision, mesh, vertex, blockIndices, claimedGridPoints,
            useAdjustmentSeeds: true, out resolved, out key);

    private static bool TryResolveVertexCore(
        in Precision precision,
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<BlockId> blockIndices,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        bool useAdjustmentSeeds,
        out Vector256<double> resolved,
        out GridPointKey key)
    {
        double quantum = precision.DecimalsThreshold;
        int capacity = Math.Max(8, blockIndices.Length);
        PlaneEquation[]? rented = null;
        Span<PlaneEquation> equationBuffer = capacity <= 16
            ? stackalloc PlaneEquation[capacity]
            : (rented = ArrayPool<PlaneEquation>.Shared.Rent(capacity));

        try
        {
            if (!BuildCompactedEquations(precision, mesh, vertex, blockIndices, quantum, equationBuffer,
                    out var equations))
            {
                // Keine verbindliche Ebene mehr (alles relaxed) → nur Raster-Snap.
                var free = mesh.GetSearchPoint(vertex);
                if (TryRoundToGrid(free, double.Exp10(precision.Decimals), out resolved, out key)
                    && (!claimedGridPoints.TryGetValue(key, out var owner) || owner == vertex))
                    return true;
                resolved = default;
                key = default;
                return false;
            }

            Vector256<double>? eavesPrior =
                TryGetEavesPrior(mesh, vertex, blockIndices, out var prior) ? prior : null;

            // Rein strukturelle Ecken (nur Ground/Wall, kein Roof): grosszuegigerer Snap-Radius,
            // weil der Search-Punkt oft Zentimeter neben dem echten Mehrebenen-Schnitt liegt.
            bool structuralOnly = true;
            foreach (var eq in equations)
            {
                if (eq.Kind == PlaneKind.General || eq.Weight < 1.0)
                {
                    structuralOnly = false;
                    break;
                }
            }
            double moveScale = 1.0;
            if (useAdjustmentSeeds)
            {
                moveScale = structuralOnly
                    ? AdjustmentMovementFactor * 4.0
                    : (equations.Length >= 3 ? AdjustmentMovementFactor * 1.5 : AdjustmentMovementFactor);
            }
            return TryResolveFromEquations(in precision, mesh, vertex,
                equations, claimedGridPoints, useAdjustmentSeeds,
                movementScale: moveScale,
                eavesPrior,
                structuralCorner: structuralOnly && useAdjustmentSeeds,
                out resolved, out key);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<PlaneEquation>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Entfernt nahezu parallele Ebenen mit gleichem Abstand (inkl. entgegengesetzter Normalen).
    /// Behaelt die Gleichung mit dem hoeheren Gewicht.
    /// </summary>
    private static int CompactNearlyDuplicateEquations(Span<PlaneEquation> equations, int count)
    {
        if (count <= 1)
            return count;
        int write = 0;
        for (int i = 0; i < count; i++)
        {
            var candidate = equations[i];
            int mergeInto = -1;
            for (int j = 0; j < write; j++)
            {
                if (NearlySamePlane(equations[j], candidate))
                {
                    mergeInto = j;
                    break;
                }
            }
            if (mergeInto < 0)
            {
                equations[write++] = candidate;
                continue;
            }
            // Hoeheres Gewicht gewinnt; Toleranz = max.
            if (candidate.Weight > equations[mergeInto].Weight
                || (candidate.Weight == equations[mergeInto].Weight
                    && candidate.Tolerance > equations[mergeInto].Tolerance))
            {
                equations[mergeInto] = new PlaneEquation(
                    candidate.Normal, candidate.D,
                    Math.Max(candidate.Tolerance, equations[mergeInto].Tolerance),
                    candidate.Kind, candidate.Weight);
            }
            else
            {
                var kept = equations[mergeInto];
                equations[mergeInto] = new PlaneEquation(
                    kept.Normal, kept.D,
                    Math.Max(kept.Tolerance, candidate.Tolerance),
                    kept.Kind, kept.Weight);
            }
        }
        return write;
    }

    private static bool NearlySamePlane(in PlaneEquation a, in PlaneEquation b)
    {
        double dot = Vector256.Dot(a.Normal, b.Normal);
        double tol = Math.Max(a.Tolerance, b.Tolerance) * 4.0 + 1e-6;
        // Ground-Splitter: etwas grosszuegiger (cm), sonst ueberbestimmen zwei fast gleiche
        // Horizontalen das Raster (iMM: Ground×2 am selben Vertex).
        // Verticals bewusst NICHT auf cm aufweiten: |ΔD| bis 1 cm liess Ecken auf die
        // gewichtete Extrusions-Ebene und exklusive Wall-Vertices auf die Fit-Ebene fallen
        // → export-nonplanar (g4s/gp9, 3–8 mm), obwohl SatisfiesAll je Vertex gruen war.
        bool bothHorizontal = IsHorizontalEquation(a) && IsHorizontalEquation(b);
        if (bothHorizontal)
            tol = Math.Max(tol, 0.02);
        if (dot >= 0.999)
            return Math.Abs(a.D - b.D) <= tol;
        if (dot <= -0.999)
            return Math.Abs(a.D + b.D) <= tol;
        return false;
    }

    private static bool IsHorizontalEquation(in PlaneEquation eq)
        => eq.Kind == PlaneKind.Horizontal
            || (Math.Abs(eq.Normal[0]) + Math.Abs(eq.Normal[1]) < 1e-6 && Math.Abs(eq.Normal[2]) > 0.9);

    private static bool IsVerticalEquation(in PlaneEquation eq)
        => eq.Kind == PlaneKind.Vertical
            || (eq.Kind != PlaneKind.Horizontal && Math.Abs(eq.Normal[2]) < 0.2);

    private static void LogFailedVertexContext(
        SolidMesh mesh, IncidentBlockMap incidentBlocks, List<VertexId> failedVertices)
    {
        if (Environment.GetEnvironmentVariable("CR_DEBUG") != "1")
            return;
        // max. Inzidenz fuer Diagnose-Buffer (CA2014: stackalloc ausserhalb der Schleife).
        int maxInc = 8;
        foreach (var vertex in failedVertices)
            maxInc = Math.Max(maxInc, incidentBlocks.GetBlocks(vertex).Length);
        Span<PlaneEquation> buf = stackalloc PlaneEquation[maxInc];
        double quantum = 0.001; // nur Diagnose; n/d der Extrusion unabhaengig von quantum
        foreach (var vertex in failedVertices)
        {
            var parts = new List<string>();
            foreach (var bi in incidentBlocks.GetBlocks(vertex))
            {
                var b = mesh.Blocks[bi];
                if (b.PlaneConstraintRelaxed)
                    continue;
                string extra = "";
                if (b.SurfaceType == SurfaceType.Wall)
                {
                    if (b.HasExtrusionGroundEdge)
                        extra += $"+ext({b.ExtrusionGroundVertexA}-{b.ExtrusionGroundVertexB})";
                    if (b.HasEavesRoofEdge) extra += "+eaves";
                    if (b.HasEavesRoofEdge
                        && WallGroundLinking.VertexIsOnLinkedEdge(vertex,
                            b.EavesRoofVertexA, b.EavesRoofVertexB))
                        extra += "@eavesVtx";
                }
                parts.Add($"{b.SurfaceType}{extra}");
            }
            DebugCr($"  fail vtx={vertex} planes=[{string.Join(",", parts)}]");

            var blocks = incidentBlocks.GetBlocks(vertex);
            // Diagnose: Filter aus (maxResidual gross), alle Inzidenzen zeigen.
            var p = mesh.GetSearchPoint(vertex);
            int nEq = 0;
            foreach (var bi in blocks)
            {
                var b = mesh.Blocks[bi];
                if (b.PlaneConstraintRelaxed || nEq >= buf.Length)
                    continue;
                buf[nEq++] = BuildPlaneEquation(mesh, b, quantum, vertex);
            }
            for (int i = 0; i < nEq; i++)
            {
                var e = buf[i];
                double r = Math.Abs(Vector256.Dot(e.Normal, p) - e.D);
                DebugCr(
                    $"    eq[{i}] kind={e.Kind} w={e.Weight:F1} n=({e.Normal[0]:F4},{e.Normal[1]:F4},{e.Normal[2]:F4}) d={e.D:F4} res={r:F4} tol={e.Tolerance:F5}");
            }
        }
    }

    /// <summary>
    /// Ebenen-Gleichung: Fit-Normal/D als Default. Walls mit Ground-Extrusions-Link nutzen die
    /// vertikale Ebene durch die Ground-Kante fuer ALLE Vertices der Wand (eine Ebene je Surface —
    /// vertex-lokale Extrusion nur am Sockel wuerde dieselbe Wall unplanar machen).
    /// <paramref name="vertex"/> bleibt fuer API-Symmetrie/Compact-Pfad reserviert.
    /// </summary>
    private static PlaneEquation BuildPlaneEquation(
        SolidMesh mesh, SurfaceBlock block, double quantum, VertexId vertex)
    {
        _ = vertex;
        var plane = block.Plane;
        PlaneKind kind = plane.Kind;
        if (block.SurfaceType == SurfaceType.Ground && kind != PlaneKind.Horizontal)
            kind = PlaneKind.Horizontal;
        else if (block.SurfaceType == SurfaceType.Wall && kind != PlaneKind.Vertical)
            kind = PlaneKind.Vertical;
        else if (block.SurfaceType == SurfaceType.Roof && kind == PlaneKind.Horizontal)
            kind = PlaneKind.General;

        var normal = plane.Normal;
        double d = plane.D;
        bool extrusionWall = false;

        // Extrusions-Wall: kanonische Vertikalebene aus Ground-Kante (keine Wall-Fit-Spiegelung —
        // sonst zerfallen koplanare Splitter mit gleicher Kante in ±n und Compact greift nicht).
        if (block.SurfaceType == SurfaceType.Wall && block.HasExtrusionGroundEdge
            && WallGroundLinking.TryGetExtrusionPlane(mesh,
                block.ExtrusionGroundVertexA, block.ExtrusionGroundVertexB,
                out var extN, out double extD))
        {
            normal = extN;
            d = extD;
            kind = PlaneKind.Vertical;
            extrusionWall = true;
        }

        double l1Tol = 0.5 * quantum
            * (Math.Abs(normal[0]) + Math.Abs(normal[1]) + Math.Abs(normal[2]));
        double exportTol = HealingTolerances.ExportPlanarity(quantum);
        double tolerance = Math.Max(l1Tol, exportTol);
        double weight = block.SurfaceType switch
        {
            SurfaceType.Wall => extrusionWall ? 8.0 : 5.0,
            SurfaceType.Ground => 6.0,
            SurfaceType.Roof => 0.4,
            SurfaceType.None => 0.3,
            _ => 1.0,
        };
        return new PlaneEquation(normal, d, tolerance, kind, weight);
    }

    private static bool TryResolveFromEquations(
        in Precision precision,
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<PlaneEquation> equations,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        bool useAdjustmentSeeds,
        double movementScale,
        Vector256<double>? eavesPrior,
        bool structuralCorner,
        out Vector256<double> resolved,
        out GridPointKey resolvedKey)
    {
        double quantum = precision.DecimalsThreshold;
        var current = mesh.GetSearchPoint(vertex);
        // Trauf-Prior: Z an horizontale Wall/Roof-Kante anlegen (weicher Start, kein harter Zwang).
        if (eavesPrior is { } ep)
            current = ep;
        double maxMovementSquared = Math.Max(1, Math.Min(3, equations.Length))
            * precision.PointThresholdSquared * (movementScale * movementScale);
        // Abstand weiter gegen Original-Search messen (nicht gegen Trauf-Prior).
        var movementOrigin = mesh.GetSearchPoint(vertex);
        double scale = double.Exp10(precision.Decimals);
        // 1 + 3n + 9*C(n,2) + 27*C(n,3) ergibt fuer die in Gebaeudeecken ueblichen
        // hoechstens vier Ebenen maximal 175 Kandidaten. Die offene 256er Hashtabelle bleibt
        // komplett auf dem Stack; bei exotisch hoeherer Inzidenz werden weitere Kandidaten
        // korrekt geprueft, lediglich nicht mehr fuer die Duplikaterkennung gespeichert.
        Span<GridPointKey> keys = stackalloc GridPointKey[192];
        Span<int> keySlots = stackalloc int[256];
        keySlots.Clear();
        int keyCount = 0;
        bool found = false;
        double bestDistanceSquared = double.MaxValue;
        var bestPoint = Vector256<double>.Zero;
        var bestKey = default(GridPointKey);

        Consider(current, scale, movementOrigin, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
            keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);

        // Soft-Ausgleichung: semantische PlaneKinds + gewichtete LS, dann als zusaetzlicher Seed.
        double softMoveCap = precision.PointThreshold * movementScale;
        if (useAdjustmentSeeds && equations.Length > 0
            && TrySoftSolve(current, equations, softMoveCap, out var soft))
        {
            DebugCr($"soft vertex={vertex} eqs={equations.Length} eavesPrior={eavesPrior is not null}");
            Consider(soft, scale, movementOrigin, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
                keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
            // Gitter-Nachbarschaft um Soft-Loesung (snap-aware, topologie-fest).
            if (TryRoundToGrid(soft, scale, out _, out var softKey))
            {
                int radius = structuralCorner
                    ? GridNeighborhoodRadiusAdjustment + 3
                    : useAdjustmentSeeds
                        ? GridNeighborhoodRadiusAdjustment
                        : GridNeighborhoodRadius;
                for (int dx = -radius; dx <= radius; dx++)
                for (int dy = -radius; dy <= radius; dy++)
                for (int dz = -radius; dz <= radius; dz++)
                {
                    var neighborKey = new GridPointKey(softKey.X + dx, softKey.Y + dy, softKey.Z + dz);
                    var neighbor = Vector256.Create(
                        neighborKey.X / scale, neighborKey.Y / scale, neighborKey.Z / scale, 0.0);
                    ConsiderRounded(neighbor, neighborKey, scale, movementOrigin, maxMovementSquared, equations,
                        quantum, claimedGridPoints, vertex, keys, keySlots, ref keyCount,
                        ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
                }
            }
        }

        // Die Projektion auf einen konvexen Schnitt von Ebenen-Slabs wird in R3 von hoechstens drei
        // aktiven Grenzen bestimmt. Neben beiden Slab-Grenzen wird auch die Mittelebene betrachtet;
        // sie liefert bei exakt konsistenten Eingaben den stabilsten Rasterkandidaten.
        for (int a = 0; a < equations.Length; a++)
        {
            var first = equations[a];
            for (int sideA = -1; sideA <= 1; sideA++)
            {
                double da = first.D + (sideA * first.Tolerance);
                // Kind-bewusste Einzelprojektion: Horizontal nur Z, Vertical nur XY-Normalrichtung.
                var projected = ProjectOntoPlaneKindAware(current, first.Normal, da, first.Kind);
                Consider(projected, scale, movementOrigin, maxMovementSquared, equations, quantum, claimedGridPoints,
                    vertex, keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint,
                    ref bestKey);
            }

            // Die Kreuzprodukte und die Determinante haengen ausschliesslich an den NORMALEN, nicht
            // an den je 3 bzw. 9 bzw. 27 verschobenen Ebenenabstaenden. Einmal je Paar/Tripel
            // vorbereiten statt in jeder Vorzeichenkombination neu berechnen -- Reihenfolge und
            // Operationen bleiben unveraendert, die Ergebnisse damit bitgleich.
            for (int b = a + 1; b < equations.Length; b++)
            {
                var second = equations[b];
                if (TryPrepareTwoPlanes(first.Normal, second.Normal, out var pair))
                {
                    for (int sideA = -1; sideA <= 1; sideA++)
                    {
                        double da = first.D + (sideA * first.Tolerance);
                        for (int sideB = -1; sideB <= 1; sideB++)
                        {
                            double db = second.D + (sideB * second.Tolerance);
                            Consider(IntersectTwoPlanes(in pair, da, db, current),
                                scale, movementOrigin, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
                                keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
                        }
                    }
                }

                for (int c = b + 1; c < equations.Length; c++)
                {
                    var third = equations[c];
                    if (!TryPrepareThreePlanes(first.Normal, second.Normal, third.Normal, out var triple))
                        continue;
                    for (int sideA = -1; sideA <= 1; sideA++)
                    {
                        double da = first.D + (sideA * first.Tolerance);
                        for (int sideB = -1; sideB <= 1; sideB++)
                        {
                            double db = second.D + (sideB * second.Tolerance);
                            for (int sideC = -1; sideC <= 1; sideC++)
                            {
                                double dc = third.D + (sideC * third.Tolerance);
                                Consider(IntersectThreePlanes(in triple, da, db, dc),
                                    scale, movementOrigin, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
                                    keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
                            }
                        }
                    }
                }
            }
        }

        resolved = bestPoint;
        resolvedKey = bestKey;
        return found;
    }

    /// <summary>
    /// Gewichtete gedämpfte Least-Squares-Loesung unter semantischen Ebenengleichungen.
    /// Horizontal/Vertical fließen bereits kanonisiert ein (siehe <see cref="BuildPlaneEquation"/>).
    /// </summary>
    private static bool TrySoftSolve(
        Vector256<double> prior,
        ReadOnlySpan<PlaneEquation> equations,
        double maxMove,
        out Vector256<double> soft)
    {
        soft = prior;
        if (equations.Length == 0)
            return true;

        if (equations.Length == 1)
        {
            var e = equations[0];
            soft = ProjectOntoPlaneKindAware(prior, e.Normal, e.D, e.Kind);
            return ClampMovement(prior, maxMove, ref soft);
        }

        // (A^T W A + λI) p = A^T W d + λ p0  — 3×3, stack.
        double λ = SoftPriorWeight;
        double m00 = λ, m01 = 0, m02 = 0, m11 = λ, m12 = 0, m22 = λ;
        double r0 = λ * prior[0], r1 = λ * prior[1], r2 = λ * prior[2];

        foreach (var e in equations)
        {
            double w = e.Weight;
            double nx = e.Normal[0], ny = e.Normal[1], nz = e.Normal[2];
            m00 += w * nx * nx;
            m01 += w * nx * ny;
            m02 += w * nx * nz;
            m11 += w * ny * ny;
            m12 += w * ny * nz;
            m22 += w * nz * nz;
            r0 += w * e.D * nx;
            r1 += w * e.D * ny;
            r2 += w * e.D * nz;
        }

        if (!TrySolveSymmetric3x3(m00, m01, m02, m11, m12, m22, r0, r1, r2, out double x, out double y, out double z))
            return false;

        soft = Vector256.Create(x, y, z, 0.0);
        // Kind-Nachprojektion: reine Horizontal-Constraints duerfen XY des Priors behalten, wenn
        // nur Horizontal-Ebenen beteiligt sind (semantisch: Grundriss fest, Hoehe gleicht aus).
        if (AllOfKind(equations, PlaneKind.Horizontal))
            soft = Vector256.Create(prior[0], prior[1], soft[2], 0.0);
        else if (AllOfKind(equations, PlaneKind.Vertical))
            soft = Vector256.Create(soft[0], soft[1], prior[2], 0.0); // Hoehe aus Prior, Grundriss gleicht aus

        return ClampMovement(prior, maxMove, ref soft);
    }

    private static bool AllOfKind(ReadOnlySpan<PlaneEquation> equations, PlaneKind kind)
    {
        foreach (var e in equations)
            if (e.Kind != kind)
                return false;
        return equations.Length > 0;
    }

    private static bool ClampMovement(Vector256<double> prior, double maxMove, ref Vector256<double> point)
    {
        var delta = point - prior;
        double distSq = Vector256.Dot(delta, delta);
        double maxSq = maxMove * maxMove;
        if (distSq <= maxSq || maxSq <= 0)
            return double.IsFinite(point[0]) && double.IsFinite(point[1]) && double.IsFinite(point[2]);
        double scale = maxMove / Math.Sqrt(distSq);
        point = Vector256.FusedMultiplyAdd(delta, Vector256.Create(scale), prior);
        return true;
    }

    private static Vector256<double> ProjectOntoPlaneKindAware(
        Vector256<double> point, Vector256<double> normal, double d, PlaneKind kind)
    {
        switch (kind)
        {
            case PlaneKind.Horizontal:
            {
                // Nur Z korrigieren (Grundriss bleibt). n=(0,0,±1) → Verschiebung nur in Z.
                double residual = Vector256.Dot(normal, point) - d;
                return Vector256.Create(point[0], point[1], point[2] - residual * normal[2], 0.0);
            }
            case PlaneKind.Vertical:
            {
                // Nur in XY entlang der Normalen verschieben; Z bleibt.
                double nx = normal[0], ny = normal[1];
                double residual = nx * point[0] + ny * point[1] - d;
                return Vector256.Create(point[0] - residual * nx, point[1] - residual * ny, point[2], 0.0);
            }
            default:
            {
                double residual = Vector256.Dot(normal, point) - d;
                return Vector256.FusedMultiplyAdd(normal, Vector256.Create(-residual), point);
            }
        }
    }

    private static bool TrySolveSymmetric3x3(
        double m00, double m01, double m02,
        double m11, double m12, double m22,
        double r0, double r1, double r2,
        out double x, out double y, out double z)
    {
        // Adjunkte der symmetrischen 3×3-Normalgleichungsmatrix.
        double c00 = m11 * m22 - m12 * m12;
        double c01 = m02 * m12 - m01 * m22;
        double c02 = m01 * m12 - m02 * m11;
        double c11 = m00 * m22 - m02 * m02;
        double c12 = m02 * m01 - m00 * m12;
        double c22 = m00 * m11 - m01 * m01;
        double det = m00 * c00 + m01 * c01 + m02 * c02;
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-18)
        {
            x = y = z = 0;
            return false;
        }
        double invDet = 1.0 / det;
        x = (c00 * r0 + c01 * r1 + c02 * r2) * invDet;
        y = (c01 * r0 + c11 * r1 + c12 * r2) * invDet;
        z = (c02 * r0 + c12 * r1 + c22 * r2) * invDet;
        return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
    }

    private static void Consider(
        Vector256<double> candidate,
        double scale,
        Vector256<double> current,
        double maxMovementSquared,
        ReadOnlySpan<PlaneEquation> equations,
        double quantum,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        VertexId vertex,
        Span<GridPointKey> keys,
        Span<int> keySlots,
        ref int keyCount,
        ref bool found,
        ref double bestDistanceSquared,
        ref Vector256<double> bestPoint,
        ref GridPointKey bestKey)
    {
        if (!TryRoundToGrid(candidate, scale, out var rounded, out var key))
            return;
        ConsiderRounded(rounded, key, scale, current, maxMovementSquared, equations, quantum,
            claimedGridPoints, vertex, keys, keySlots, ref keyCount,
            ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
    }

    private static void ConsiderRounded(
        Vector256<double> rounded,
        GridPointKey key,
        double scale, // unused; kept for call-site symmetry with Consider
        Vector256<double> current,
        double maxMovementSquared,
        ReadOnlySpan<PlaneEquation> equations,
        double quantum,
        Dictionary<GridPointKey, VertexId> claimedGridPoints,
        VertexId vertex,
        Span<GridPointKey> keys,
        Span<int> keySlots,
        ref int keyCount,
        ref bool found,
        ref double bestDistanceSquared,
        ref Vector256<double> bestPoint,
        ref GridPointKey bestKey)
    {
        // Bereits von einem ANDEREN Vertex beanspruchte Rasterzelle -- derselbe physische Punkt darf
        // nicht zwei verschiedenen virtuellen Vertex-IDs zugewiesen werden.
        if (claimedGridPoints.TryGetValue(key, out var owner) && owner != vertex)
            return;
        if (!TryAddCandidateKey(key, keys, keySlots, ref keyCount))
            return;

        var delta = rounded - current;
        double distanceSquared = Vector256.Dot(delta, delta);
        if (distanceSquared > maxMovementSquared || !SatisfiesAll(rounded, equations, quantum))
            return;
        if (!found || distanceSquared < bestDistanceSquared
            || (distanceSquared == bestDistanceSquared && LexicographicallyBefore(key, bestKey)))
        {
            found = true;
            bestDistanceSquared = distanceSquared;
            bestPoint = rounded;
            bestKey = key;
        }
    }

    private static bool TryAddCandidateKey(
        GridPointKey key, Span<GridPointKey> keys, Span<int> slots, ref int keyCount)
    {
        if (keyCount >= keys.Length)
            return true;

        ulong hash = unchecked(
            ((ulong)key.X * 0x9E3779B185EBCA87UL)
            ^ ((ulong)key.Y * 0xC2B2AE3D27D4EB4FUL)
            ^ ((ulong)key.Z * 0x165667B19E3779F9UL));
        // Der Hash darf bewusst die vorzeichenbehaftete int-Grenze überschreiten. Das Projekt prüft
        // arithmetische Overflows auch in Release; die Reduktion auf die Tabellengröße ist hier die
        // beabsichtigte Bitinterpretation und keine numerische Konvertierung.
        int slot = unchecked((int)(hash ^ (hash >> 32))) & (slots.Length - 1);
        while (true)
        {
            int entry = slots[slot];
            if (entry == 0)
            {
                keys[keyCount] = key;
                slots[slot] = ++keyCount;
                return true;
            }
            if (keys[entry - 1] == key)
                return false;
            slot = (slot + 1) & (slots.Length - 1);
        }
    }

    private static bool TryRoundToGrid(
        Vector256<double> point,
        double scale,
        out Vector256<double> rounded,
        out GridPointKey key)
    {
        double sx = Math.Round(point[0] * scale, MidpointRounding.ToEven);
        double sy = Math.Round(point[1] * scale, MidpointRounding.ToEven);
        double sz = Math.Round(point[2] * scale, MidpointRounding.ToEven);
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || !double.IsFinite(sz)
            || sx < long.MinValue || sx > long.MaxValue
            || sy < long.MinValue || sy > long.MaxValue
            || sz < long.MinValue || sz > long.MaxValue)
        {
            rounded = default;
            key = default;
            return false;
        }
        key = new GridPointKey((long)sx, (long)sy, (long)sz);
        rounded = Vector256.Create(sx / scale, sy / scale, sz / scale, 0.0);
        return true;
    }

    private static bool SatisfiesAll(
        Vector256<double> point, ReadOnlySpan<PlaneEquation> equations, double quantum)
    {
        double numericalSlack = Math.Max(1e-12, quantum * 1e-9);
        foreach (var equation in equations)
        {
            double residual = Math.Abs(Vector256.Dot(equation.Normal, point) - equation.D);
            if (residual > equation.Tolerance + numericalSlack)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Der von den Ebenenabständen unabhängige Teil des Schnitts ZWEIER Ebenen: Schnittrichtung,
    /// die beiden Ankerbasen und der Kehrwert der quadrierten Richtungslänge.
    /// </summary>
    private readonly record struct TwoPlaneBasis(
        Vector256<double> Direction,
        Vector256<double> AnchorFromFirst,
        Vector256<double> AnchorFromSecond,
        double Inverse);

    /// <summary>Der von den Ebenenabständen unabhängige Teil des Schnitts DREIER Ebenen.</summary>
    private readonly record struct ThreePlaneBasis(
        Vector256<double> C23,
        Vector256<double> C31,
        Vector256<double> C12,
        double Inverse);

    private static bool TryPrepareTwoPlanes(
        Vector256<double> n1, Vector256<double> n2, out TwoPlaneBasis basis)
    {
        var direction = n1.CrossProduct(n2);
        double lengthSquared = Vector256.Dot(direction, direction);
        if (lengthSquared < 1e-12)
        {
            basis = default;
            return false;
        }
        basis = new TwoPlaneBasis(direction, n2.CrossProduct(direction), direction.CrossProduct(n1),
            1.0 / lengthSquared);
        return true;
    }

    private static Vector256<double> IntersectTwoPlanes(
        in TwoPlaneBasis basis, double d1, double d2, Vector256<double> near)
    {
        var anchor = Vector256.FusedMultiplyAdd(
            basis.AnchorFromFirst, Vector256.Create(d1 * basis.Inverse),
            basis.AnchorFromSecond * (d2 * basis.Inverse));
        double t = Vector256.Dot(basis.Direction, near - anchor) * basis.Inverse;
        return Vector256.FusedMultiplyAdd(basis.Direction, Vector256.Create(t), anchor);
    }

    private static bool TryPrepareThreePlanes(
        Vector256<double> n1, Vector256<double> n2, Vector256<double> n3, out ThreePlaneBasis basis)
    {
        var c23 = n2.CrossProduct(n3);
        double determinant = Vector256.Dot(n1, c23);
        if (Math.Abs(determinant) < 1e-12)
        {
            basis = default;
            return false;
        }
        basis = new ThreePlaneBasis(c23, n3.CrossProduct(n1), n1.CrossProduct(n2),
            1.0 / determinant);
        return true;
    }

    private static Vector256<double> IntersectThreePlanes(
        in ThreePlaneBasis basis, double d1, double d2, double d3)
        => Vector256.FusedMultiplyAdd(basis.C23, Vector256.Create(d1 * basis.Inverse),
            Vector256.FusedMultiplyAdd(basis.C31, Vector256.Create(d2 * basis.Inverse),
                basis.C12 * (d3 * basis.Inverse)));

    private static bool LexicographicallyBefore(
        GridPointKey candidate, GridPointKey currentBest)
        => candidate.X < currentBest.X
            || (candidate.X == currentBest.X && (candidate.Y < currentBest.Y
                || (candidate.Y == currentBest.Y && candidate.Z < currentBest.Z)));

    private static bool TrySelectConstraintToRelax(
        SolidMesh mesh,
        IncidentBlockMap incidentBlocks,
        List<VertexId> failedVertices,
        double[] areaCache,
        BitSet candidateIndices,
        out SurfaceBlock selected)
    {
        selected = null!;
        candidateIndices.Clear();
        foreach (var vertex in failedVertices)
        {
            foreach (var blockIndex in incidentBlocks.GetBlocks(vertex))
            {
                var candidate = mesh.Blocks[blockIndex];
                if (candidate.PlaneConstraintRelaxed)
                    continue;
                // Wall (Vertical) und Ground (Horizontal): nie relaxieren — grosse planare Flaechen.
                if (candidate.SurfaceType is SurfaceType.Wall or SurfaceType.Ground)
                    continue;
                candidateIndices.Set(blockIndex);
            }
        }

        int bestRank = int.MaxValue;
        double bestArea = double.MaxValue;
        foreach (int blockIndexValue in candidateIndices)
        {
            var blockIndex = new BlockId(blockIndexValue);
            var block = mesh.Blocks[blockIndex];
            bool triangle = IsTrianglePolygon(mesh, block);
            // Nur None/Roof erreichbar. Dreiecke zuerst (kein TIN noetig).
            int rank = triangle ? 0 : block.SurfaceType switch
            {
                SurfaceType.None => 1,
                SurfaceType.Roof => 2,
                _ => 3,
            };
            double area = areaCache[blockIndex];
            if (double.IsNaN(area))
                areaCache[blockIndex] = area = ComputeBlockArea(mesh, block);
            if (rank > bestRank || (rank == bestRank && area >= bestArea))
                continue;
            bestRank = rank;
            bestArea = area;
            selected = block;
        }
        return selected is not null;
    }

    private static bool IsTrianglePolygon(SolidMesh mesh, SurfaceBlock block)
    {
        if (block.ExteriorBoundaryRingStarts.Count != 1 || block.InteriorBoundaryRingStarts.Count != 0)
            return false;
        return Stitching.TryCollectFixedRing(mesh, block,
            block.ExteriorBoundaryRingStarts[0], out var ring) && ring.Length == 3;
    }

    private static double ComputeBlockArea(SolidMesh mesh, SurfaceBlock block)
    {
        double area = 0.0;
        foreach (var triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            var a = mesh.GetSurfacePoint(block, new VertexId(mesh.TriVerts[triangle.Edge(0)]));
            var b = mesh.GetSurfacePoint(block, new VertexId(mesh.TriVerts[triangle.Edge(1)]));
            var c = mesh.GetSurfacePoint(block, new VertexId(mesh.TriVerts[triangle.Edge(2)]));
            var cross = (b - a).CrossProduct(c - a);
            area += 0.5 * Math.Sqrt(Vector256.Dot(cross, cross));
        }
        return area;
    }


    private static bool ValidateAll(
        in Precision precision,
        SolidMesh mesh,
        IncidentBlockMap incidentBlocks)
    {
        double quantum = precision.DecimalsThreshold;
        // buffer ausserhalb der Vertex-Schleife (CA2014); max. Inzidenz abschaetzen.
        int maxBlocks = 8;
        for (int v = 0; v < incidentBlocks.VertexCount; v++)
            maxBlocks = Math.Max(maxBlocks, incidentBlocks.GetBlocks(new VertexId(v)).Length);
        Span<PlaneEquation> eqBuf = stackalloc PlaneEquation[maxBlocks];
        for (int vertexValue = 0; vertexValue < incidentBlocks.VertexCount; vertexValue++)
        {
            var vertex = new VertexId(vertexValue);
            var blocks = incidentBlocks.GetBlocks(vertex);
            if (blocks.IsEmpty)
                continue;
            var point = mesh.GetFinalPoint(mesh.Blocks[blocks[0]], vertex);
            if (!BuildCompactedEquations(precision, mesh, vertex, blocks, quantum, eqBuf, out var equations))
                continue;
            if (!SatisfiesAll(point, equations, quantum))
            {
                DebugCr($"ValidateAll fail vtx={vertex} eqs={equations.Length}");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Baut und kompaktifiziert Ebenengleichungen wie <see cref="TryResolveVertexCore"/>.
    /// </summary>
    private static bool BuildCompactedEquations(
        Precision precision,
        SolidMesh mesh,
        VertexId vertex,
        ReadOnlySpan<BlockId> blockIndices,
        double quantum,
        Span<PlaneEquation> buffer,
        out ReadOnlySpan<PlaneEquation> equations)
    {
        var search = mesh.GetSearchPoint(vertex);
        // Ebenen mit Residuum ≫ PointThreshold am Search-Punkt sind keine echten Zwänge
        // (gebogene Wall-Patches / T-Junction). Schwelle absichtlich grob (dm), damit nur
        // meter-weite Fehl-Inzidenzen entfallen — nicht mm-Rauschen.
        double maxIncidentResidual = HealingTolerances.CoordinateMaxIncidentResidual(in precision);

        // Extrusion gewinnt gegen Fit-Walls: (1) hohes Residuum, (2) fast parallel zur Extrusion.
        // Orthogonal sitzende Fit-Walls (zweite Fassade) bleiben.
        Span<PlaneEquation> extScratch = stackalloc PlaneEquation[8];
        int extCount = 0;
        foreach (var blockIndex in blockIndices)
        {
            var b = mesh.Blocks[blockIndex];
            if (b.PlaneConstraintRelaxed || b.SurfaceType != SurfaceType.Wall
                || !b.HasExtrusionGroundEdge || extCount >= extScratch.Length)
                continue;
            extScratch[extCount++] = BuildPlaneEquation(mesh, b, quantum, vertex);
        }
        double dropFitWallResidual = HealingTolerances.CoordinateDropFitWallResidual(in precision);

        int equationCount = 0;
        foreach (var blockIndex in blockIndices)
        {
            var block = mesh.Blocks[blockIndex];
            if (block.PlaneConstraintRelaxed)
                continue;
            if (equationCount >= buffer.Length)
                break;
            var eq = BuildPlaneEquation(mesh, block, quantum, vertex);
            double residual = Math.Abs(Vector256.Dot(eq.Normal, search) - eq.D);
            // Wall/Ground: topologische Inzidenz ist verbindlich — Residual-Drop würde
            // export-seitig non-planare Polygone erzeugen (CR ok, SolidValidation fail;
            // TestKlein g4s/gp9/iMM). Nur Roof/None dürfen bei grobem Residuum entfallen.
            if (residual > maxIncidentResidual
                && block.SurfaceType is not (SurfaceType.Wall or SurfaceType.Ground))
                continue;

            // Parallel-zu-Extrusion-Drop nur noch bei GROSSEM Residuum (dm): sonst werden
            // leicht versetzte Fit-Walls an Extrusions-Ecken still verworfen und das
            // Export-Polygon der Fit-Wall non-planar (cm). Echte Duplikat-Extrusionen
            // mit Residuum ≫ PlaneThreshold entfallen weiterhin.
            if (extCount > 0
                && block.SurfaceType == SurfaceType.Wall
                && !block.HasExtrusionGroundEdge
                && residual > dropFitWallResidual)
            {
                bool parallelToExt = false;
                for (int e = 0; e < extCount; e++)
                {
                    if (Math.Abs(Vector256.Dot(eq.Normal, extScratch[e].Normal)) >= 0.98)
                    {
                        parallelToExt = true;
                        break;
                    }
                }
                if (parallelToExt)
                    continue;
            }

            buffer[equationCount++] = eq;
        }
        // Nur nahezu identische Ebenen mergen (koplanare Ground-/Wall-Splitter).
        equationCount = CompactNearlyDuplicateEquations(buffer, equationCount);
        // Fast parallele Verticals am selben Vertex auf die staerkere reduzieren —
        // orthogonale Fassaden-Ecken (|dot|≪0.98) bleiben unangetastet.
        equationCount = CollapseNearlyParallelVerticals(buffer, equationCount, search);
        equations = buffer[..equationCount];
        return equationCount > 0;
    }

    /// <summary>
    /// An EINEM Vertex: zwei Verticals mit |n1·n2| ≥ 0.98 sind stets überbestimmt
    /// (parallele Ebenen). Behalte die mit höherem Gewicht, bei Gleichstand die mit
    /// kleinerem Residuum am Search-Punkt. Block-weites <c>UnifyNearlyParallelWallPlanes</c>
    /// sorgt davor, dass alle Vertices derselben Fassade dieselbe Gleichung sehen.
    /// </summary>
    private static int CollapseNearlyParallelVerticals(
        Span<PlaneEquation> equations, int count, Vector256<double> search)
    {
        if (count <= 1)
            return count;
        bool removed;
        do
        {
            removed = false;
            for (int i = 0; i < count && !removed; i++)
            {
                if (!IsVerticalEquation(equations[i]))
                    continue;
                for (int j = i + 1; j < count; j++)
                {
                    if (!IsVerticalEquation(equations[j]))
                        continue;
                    double signedDot = Vector256.Dot(equations[i].Normal, equations[j].Normal);
                    if (Math.Abs(signedDot) < 0.98)
                        continue;
                    double ri = Math.Abs(Vector256.Dot(equations[i].Normal, search) - equations[i].D);
                    double rj = Math.Abs(Vector256.Dot(equations[j].Normal, search) - equations[j].D);
                    int drop;
                    if (equations[i].Weight > equations[j].Weight)
                        drop = j;
                    else if (equations[j].Weight > equations[i].Weight)
                        drop = i;
                    else
                        drop = ri <= rj ? j : i;
                    for (int k = drop; k < count - 1; k++)
                        equations[k] = equations[k + 1];
                    count--;
                    removed = true;
                    break;
                }
            }
        } while (removed);
        return count;
    }

    /// <summary>
    /// Leichter TopologyGuard: kein reales Dreieck darf nach dem Snap flaechenmaessig kollabieren.
    /// </summary>
    private static bool TopologyGuardNoCollapsedTriangles(in Precision precision, SolidMesh mesh)
    {
        // Wie SurfaceExport: doubleArea^2 muss ueber dem Raster-Rauschen bleiben.
        // Nur Blocks die als Polygon exportiert werden (nicht TIN): bei TIN prueft Export je Dreieck
        // selbst und darf einzelne degenerierte Innen-Dreiecke hart ablehnen — hier wuerde ein
        // einziges Sliver-CDT-Dreieck im Inneren einer sonst gueltigen Polygon-Flaeche den ganzen
        // Building-Erfolg verwerfen, obwohl der Polygon-Export nur den Rand nutzt.
        double minDoubleAreaSq = precision.DecimalsThresholdSquared * precision.DecimalsThresholdSquared;
        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0 || block.ExportAsTriangles)
                continue;
            // Nur Rand-relevante Degeneration: wenn ALLE realen Dreiecke kollabieren, ist der Block tot.
            // Ein einzelnes Innen-Sliver ist fuer den Polygon-Export egal.
            int real = 0, collapsed = 0;
            foreach (var triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                real++;
                var a = mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[triangle.Edge(0)]));
                var b = mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[triangle.Edge(1)]));
                var c = mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[triangle.Edge(2)]));
                var cross = (b - a).CrossProduct(c - a);
                if (Vector256.Dot(cross, cross) < minDoubleAreaSq)
                    collapsed++;
            }
            if (real > 0 && collapsed == real)
            {
                DebugCr($"TopologyGuard: block={block.Index} type={block.SurfaceType} all {real} triangles collapsed");
                return false;
            }
        }
        return true;
    }

    private static void RecordCoordinateShift(
        in Precision precision, SolidMesh mesh, IncidentBlockMap incidentBlocks, HealingLog? log)
    {
        if (log is null)
            return;
        double maxShiftSquared = 0;
        for (int vertexValue = 0; vertexValue < incidentBlocks.VertexCount; vertexValue++)
        {
            var vertex = new VertexId(vertexValue);
            var blocks = incidentBlocks.GetBlocks(vertex);
            if (blocks.IsEmpty)
                continue;
            var delta = mesh.GetFinalPoint(mesh.Blocks[blocks[0]], vertex)
                - mesh.GetInitialSearchPoint(vertex);
            double deltaSquared = Vector256.Dot(delta, delta);
            if (deltaSquared <= precision.DecimalsThresholdSquared)
                continue;
            log.CoordinatesMoved++;
            if (deltaSquared > maxShiftSquared)
                maxShiftSquared = deltaSquared;
        }
        if (maxShiftSquared > 0)
            log.MaxCoordinateShift = Math.Sqrt(maxShiftSquared);
    }
}

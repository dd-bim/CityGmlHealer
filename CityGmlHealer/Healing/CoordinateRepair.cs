using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Buffers;
using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 7: bestimmt genau eine bereits auf <see cref="Precision.Decimals"/> gerundete Koordinate
/// fuer jede im Mesh verwendete virtuelle Vertex-ID. Hoechstens drei aktive Ebenengrenzen erzeugen
/// einen Kandidaten; gueltig ist er aber nur, wenn er INNERHALB der durch die Dezimalrundung
/// verursachten Distanzgrenze ALLER weiterhin verbindlichen anliegenden Ebenen liegt.
///
/// Existiert kein gemeinsamer Rasterpunkt, werden Plane-Zwaenge global und deterministisch gelockert:
/// bereits dreieckige Polygone zuerst, danach synthetische Lochflaechen, Roof, Ground und erst zuletzt
/// Wall; innerhalb derselben Klasse gewinnt die kleinere Flaeche. Ein nicht dreieckiger gelockerter
/// Block wird beim Export als mehrere Dreieckspolygone derselben semantischen Surface ausgegeben.
/// </summary>
public static class CoordinateRepair
{
    private readonly record struct PlaneEquation(Vector256<double> Normal, double D, double Tolerance);
    private readonly record struct GridPointKey(long X, long Y, long Z);

    private readonly record struct IncidentBlockMap(int[] Offsets, int[] BlockIndices)
    {
        public int VertexCount => Offsets.Length - 1;

        public ReadOnlySpan<int> GetBlocks(int vertex)
            => BlockIndices.AsSpan(Offsets[vertex], Offsets[vertex + 1] - Offsets[vertex]);
    }

    public static bool TryRecalculateMultiPlanePoints(
        in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        var incidentBlocks = CollectIncidentBlocks(mesh);
        var areaCache = new double[mesh.Blocks.Count];
        Array.Fill(areaCache, double.NaN);
        var failedVertices = new List<int>();
        var relaxationCandidates = new BitSet(mesh.Blocks.Count);
        // Belegte Rasterzellen je Durchlauf: verhindert, dass zwei ORIGINAL verschiedene, korrekt
        // nicht global deduplizierte Vertices (Abstand > PointThreshold) unabhaengig voneinander
        // auf demselben gerundeten Punkt landen (Nutzer-Fund: SurfaceExport-Kollisionen/kollabierte
        // Dreiecke). Wird jeden Durchlauf neu geleert, da sich Ebenenzwaenge zwischen Durchlaeufen
        // aendern koennen.
        var claimedGridPoints = new Dictionary<GridPointKey, int>(mesh.VertexCount);
        var resolvedThisPass = new BitSet(incidentBlocks.VertexCount);
        int relaxationGuard = mesh.Blocks.Count + 1;

        while (relaxationGuard-- > 0)
        {
            failedVertices.Clear();
            claimedGridPoints.Clear();
            resolvedThisPass.Clear();

            // Phase 1: Vertices, die OHNE jede Bewegung bereits alle Ebenen erfuellen, beanspruchen
            // ihre Rasterzelle zuerst -- sie sollen niemals einem Vertex weichen muessen, der wegen
            // eines Mehrebenen-Zwangs tatsaechlich verschoben werden muss (derselbe physische Punkt
            // waere sonst von der Bearbeitungsreihenfolge abhaengig).
            for (int vertex = 0; vertex < incidentBlocks.VertexCount; vertex++)
            {
                var blocks = incidentBlocks.GetBlocks(vertex);
                if (blocks.IsEmpty)
                    continue;
                if (!IsStableWithoutMovement(in precision, mesh, blocks, mesh.GetSearchPoint(vertex)))
                    continue;
                if (!TryResolveVertex(in precision, mesh, vertex, blocks, claimedGridPoints,
                    out var resolved, out var key))
                    continue; // seltener Zufallsfall (z. B. Kollision mit einer anderen stabilen Zelle) -- Phase 2 behandelt ihn regulaer
                mesh.SetResolvedPoint(vertex, resolved);
                claimedGridPoints[key] = vertex;
                resolvedThisPass.Set(vertex);
            }

            // Phase 2: die restlichen Vertices (echte Mehrebenen-Korrektur noetig) respektieren die
            // bereits in Phase 1 (und untereinander) beanspruchten Zellen.
            for (int vertex = 0; vertex < incidentBlocks.VertexCount; vertex++)
            {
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
                    return false;
                double maxShiftSquared = 0;
                for (int vertex = 0; vertex < incidentBlocks.VertexCount; vertex++)
                {
                    var blocks = incidentBlocks.GetBlocks(vertex);
                    if (blocks.IsEmpty)
                        continue;
                    var delta = mesh.GetFinalPoint(mesh.Blocks[blocks[0]], vertex)
                        - mesh.GetInitialSearchPoint(vertex);
                    double deltaSquared = Vector256.Dot(delta, delta);
                    if (deltaSquared <= precision.DecimalsThresholdSquared)
                        continue;
                    if (log is not null) log.CoordinatesMoved++;
                    if (deltaSquared > maxShiftSquared) maxShiftSquared = deltaSquared;
#if DEBUG
                    HealerDiagnostics.CoordinateRepairApplied++;
#endif
                }
                if (log is not null && maxShiftSquared > 0)
                    log.MaxCoordinateShift = Math.Sqrt(maxShiftSquared);
                return true;
            }

            if (!TrySelectConstraintToRelax(mesh, incidentBlocks, failedVertices,
                areaCache, relaxationCandidates, out var block))
            {
#if DEBUG
                HealerDiagnostics.CoordinateRepairFailed++;
#endif
                return false;
            }

            block.PlaneConstraintRelaxed = true;
#if DEBUG
            HealerDiagnostics.CoordinatePlaneConstraintsRelaxed++;
#endif
            if (!IsTrianglePolygon(mesh, block))
            {
                block.ExportAsTriangles = true;
#if DEBUG
                HealerDiagnostics.CoordinateSurfacesTriangulated++;
#endif
            }
        }

#if DEBUG
        HealerDiagnostics.CoordinateRepairFailed++;
#endif
        return false;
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
            foreach (int triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                int baseVertex = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertex = mesh.TriVerts[baseVertex + corner];
                    if (vertex == SolidMesh.GhostVertex || !seen.Add(vertex))
                        continue;
                    offsets[vertex + 1]++;
                }
            }
        }

        for (int vertex = 1; vertex < offsets.Length; vertex++)
            offsets[vertex] += offsets[vertex - 1];
        var blockIndices = new int[offsets[^1]];
        var writeOffsets = offsets.AsSpan(0, mesh.VertexCount).ToArray();

        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;
            seen.Clear();
            foreach (int triangle in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(triangle))
                    continue;
                int baseVertex = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertex = mesh.TriVerts[baseVertex + corner];
                    if (vertex != SolidMesh.GhostVertex && seen.Add(vertex))
                        blockIndices[writeOffsets[vertex]++] = block.Index;
                }
            }
        }
        return new IncidentBlockMap(offsets, blockIndices);
    }

    /// <summary>
    /// Prüft, ob die UNVERÄNDERTE (nur auf das Dezimalraster gerundete) Position eines Vertex
    /// bereits alle anliegenden, noch verbindlichen Ebenen erfüllt -- exakt dieselbe
    /// Toleranzformel wie <see cref="ValidateAll"/>. Solche Vertices brauchen keine
    /// Mehrebenen-Korrektur und sollen ihre Rasterzelle vor jedem tatsächlich verschobenen
    /// Vertex beanspruchen (siehe <see cref="TryRecalculateMultiPlanePoints"/> Phase 1).
    /// </summary>
    private static bool IsStableWithoutMovement(
        in Precision precision, SolidMesh mesh, ReadOnlySpan<int> blockIndices, Vector256<double> current)
    {
        double scale = double.Exp10(precision.Decimals);
        if (!TryRoundToGrid(current, scale, out var rounded, out _))
            return false;
        double quantum = precision.DecimalsThreshold;
        foreach (int blockIndex in blockIndices)
        {
            var block = mesh.Blocks[blockIndex];
            if (block.PlaneConstraintRelaxed)
                continue;
            var normal = block.Plane.Normal;
            double tolerance = 0.5 * quantum
                * (Math.Abs(normal[0]) + Math.Abs(normal[1]) + Math.Abs(normal[2]));
            if (Math.Abs(block.Plane.DistanceToPoint(rounded)) > tolerance + Math.Max(1e-12, quantum * 1e-9))
                return false;
        }
        return true;
    }

    private static bool TryResolveVertex(
        in Precision precision,
        SolidMesh mesh,
        int vertex,
        ReadOnlySpan<int> blockIndices,
        Dictionary<GridPointKey, int> claimedGridPoints,
        out Vector256<double> resolved,
        out GridPointKey key)
    {
        double quantum = precision.DecimalsThreshold;
        PlaneEquation[]? rented = null;
        Span<PlaneEquation> equationBuffer = blockIndices.Length <= 8
            ? stackalloc PlaneEquation[blockIndices.Length]
            : (rented = ArrayPool<PlaneEquation>.Shared.Rent(blockIndices.Length));
        int equationCount = 0;
        foreach (int blockIndex in blockIndices)
        {
            var block = mesh.Blocks[blockIndex];
            if (block.PlaneConstraintRelaxed)
                continue;
            var normal = block.Plane.Normal;
            double tolerance = 0.5 * quantum
                * (Math.Abs(normal[0]) + Math.Abs(normal[1]) + Math.Abs(normal[2]));
            equationBuffer[equationCount++] = new PlaneEquation(normal, block.Plane.D, tolerance);
        }

        try
        {
            return TryResolveVertexCore(in precision, mesh, vertex,
                equationBuffer[..equationCount], claimedGridPoints, out resolved, out key);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<PlaneEquation>.Shared.Return(rented);
        }
    }

    private static bool TryResolveVertexCore(
        in Precision precision,
        SolidMesh mesh,
        int vertex,
        ReadOnlySpan<PlaneEquation> equations,
        Dictionary<GridPointKey, int> claimedGridPoints,
        out Vector256<double> resolved,
        out GridPointKey resolvedKey)
    {
        double quantum = precision.DecimalsThreshold;
        var current = mesh.GetSearchPoint(vertex);
        double maxMovementSquared = Math.Max(1, Math.Min(3, equations.Length))
            * precision.PointThresholdSquared;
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

        Consider(current, scale, current, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
            keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);

        // Die Projektion auf einen konvexen Schnitt von Ebenen-Slabs wird in R3 von hoechstens drei
        // aktiven Grenzen bestimmt. Neben beiden Slab-Grenzen wird auch die Mittelebene betrachtet;
        // sie liefert bei exakt konsistenten Eingaben den stabilsten Rasterkandidaten.
        for (int a = 0; a < equations.Length; a++)
        {
            var first = equations[a];
            for (int sideA = -1; sideA <= 1; sideA++)
            {
                double da = first.D + (sideA * first.Tolerance);
                double distance = Vector256.Dot(first.Normal, current) - da;
                Consider(Vector256.FusedMultiplyAdd(first.Normal, Vector256.Create(-distance), current),
                    scale, current, maxMovementSquared, equations, quantum, claimedGridPoints, vertex, keys, keySlots,
                    ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
            }

            for (int b = a + 1; b < equations.Length; b++)
            {
                var second = equations[b];
                for (int sideA = -1; sideA <= 1; sideA++)
                for (int sideB = -1; sideB <= 1; sideB++)
                {
                    double da = first.D + (sideA * first.Tolerance);
                    double db = second.D + (sideB * second.Tolerance);
                    if (TryIntersectTwo(first.Normal, da, second.Normal, db, current, out var point))
                        Consider(point, scale, current, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
                            keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
                }

                for (int c = b + 1; c < equations.Length; c++)
                {
                    var third = equations[c];
                    for (int sideA = -1; sideA <= 1; sideA++)
                    for (int sideB = -1; sideB <= 1; sideB++)
                    for (int sideC = -1; sideC <= 1; sideC++)
                    {
                        double da = first.D + (sideA * first.Tolerance);
                        double db = second.D + (sideB * second.Tolerance);
                        double dc = third.D + (sideC * third.Tolerance);
                        if (TryIntersectThree(first.Normal, da, second.Normal, db,
                            third.Normal, dc, out var point))
                            Consider(point, scale, current, maxMovementSquared, equations, quantum, claimedGridPoints, vertex,
                                keys, keySlots, ref keyCount, ref found, ref bestDistanceSquared, ref bestPoint, ref bestKey);
                    }
                }
            }
        }

        resolved = bestPoint;
        resolvedKey = bestKey;
        return found;
    }

    private static void Consider(
        Vector256<double> candidate,
        double scale,
        Vector256<double> current,
        double maxMovementSquared,
        ReadOnlySpan<PlaneEquation> equations,
        double quantum,
        Dictionary<GridPointKey, int> claimedGridPoints,
        int vertex,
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
        // Bereits von einem ANDEREN Vertex beanspruchte Rasterzelle -- derselbe physische Punkt darf
        // nicht zwei verschiedenen virtuellen Vertex-IDs zugewiesen werden (siehe Typ-Doku /
        // TryRecalculateMultiPlanePoints Phase 1/2).
        if (claimedGridPoints.TryGetValue(key, out int owner) && owner != vertex)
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

    private static bool TryIntersectTwo(
        Vector256<double> n1, double d1,
        Vector256<double> n2, double d2,
        Vector256<double> near,
        out Vector256<double> point)
    {
        var direction = n1.CrossProduct(n2);
        double lengthSquared = Vector256.Dot(direction, direction);
        if (lengthSquared < 1e-12)
        {
            point = default;
            return false;
        }
        double inverse = 1.0 / lengthSquared;
        var anchor = Vector256.FusedMultiplyAdd(n2.CrossProduct(direction), Vector256.Create(d1 * inverse),
            direction.CrossProduct(n1) * (d2 * inverse));
        double t = Vector256.Dot(direction, near - anchor) * inverse;
        point = Vector256.FusedMultiplyAdd(direction, Vector256.Create(t), anchor);
        return true;
    }

    private static bool TryIntersectThree(
        Vector256<double> n1, double d1,
        Vector256<double> n2, double d2,
        Vector256<double> n3, double d3,
        out Vector256<double> point)
    {
        var c23 = n2.CrossProduct(n3);
        double determinant = Vector256.Dot(n1, c23);
        if (Math.Abs(determinant) < 1e-12)
        {
            point = default;
            return false;
        }
        double inverse = 1.0 / determinant;
        point = Vector256.FusedMultiplyAdd(c23, Vector256.Create(d1 * inverse),
            Vector256.FusedMultiplyAdd(n3.CrossProduct(n1), Vector256.Create(d2 * inverse),
                n1.CrossProduct(n2) * (d3 * inverse)));
        return true;
    }

    private static bool LexicographicallyBefore(
        GridPointKey candidate, GridPointKey currentBest)
        => candidate.X < currentBest.X
            || (candidate.X == currentBest.X && (candidate.Y < currentBest.Y
                || (candidate.Y == currentBest.Y && candidate.Z < currentBest.Z)));

    private static bool TrySelectConstraintToRelax(
        SolidMesh mesh,
        IncidentBlockMap incidentBlocks,
        List<int> failedVertices,
        double[] areaCache,
        BitSet candidateIndices,
        out SurfaceBlock selected)
    {
        selected = null!;
        candidateIndices.Clear();
        foreach (int vertex in failedVertices)
        {
            foreach (int blockIndex in incidentBlocks.GetBlocks(vertex))
                if (!mesh.Blocks[blockIndex].PlaneConstraintRelaxed)
                    candidateIndices.Set(blockIndex);
        }

        int bestRank = int.MaxValue;
        double bestArea = double.MaxValue;
        foreach (int blockIndex in candidateIndices)
        {
            var block = mesh.Blocks[blockIndex];
            bool triangle = IsTrianglePolygon(mesh, block);
            int rank = triangle ? 0 : block.SurfaceType switch
            {
                SurfaceType.None => 1,
                SurfaceType.Roof => 2,
                SurfaceType.Ground => 3,
                _ => 4,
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
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseVertex = triangle * 3;
            var a = mesh.GetSurfacePoint(block, mesh.TriVerts[baseVertex]);
            var b = mesh.GetSurfacePoint(block, mesh.TriVerts[baseVertex + 1]);
            var c = mesh.GetSurfacePoint(block, mesh.TriVerts[baseVertex + 2]);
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
        for (int vertex = 0; vertex < incidentBlocks.VertexCount; vertex++)
        {
            var blocks = incidentBlocks.GetBlocks(vertex);
            if (blocks.IsEmpty)
                continue;
            var point = mesh.GetFinalPoint(mesh.Blocks[blocks[0]], vertex);
            foreach (int blockIndex in blocks)
            {
                var block = mesh.Blocks[blockIndex];
                if (block.PlaneConstraintRelaxed)
                    continue;
                var normal = block.Plane.Normal;
                double tolerance = 0.5 * quantum
                    * (Math.Abs(normal[0]) + Math.Abs(normal[1]) + Math.Abs(normal[2]));
                if (Math.Abs(block.Plane.DistanceToPoint(point)) > tolerance + Math.Max(1e-12, quantum * 1e-9))
                    return false;
            }
        }
        return true;
    }
}

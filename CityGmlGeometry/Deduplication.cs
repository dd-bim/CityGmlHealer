using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

/// <summary>
/// <paramref name="VertexOfPoint"/>: Array, das für jeden Punkt die Vertex-ID enthält.
/// <paramref name="VertexPointOffsets"/>: Array, das für jede Vertex-ID den Start- und Endindex der zugehörigen Punkte im <paramref name="VertexPointIndices"/>-Array angibt.
/// <paramref name="VertexPointIndices"/>: Array, das die Indizes der Punkte enthält, die zu jeder Vertex-ID gehören.
/// <paramref name="GapVertexCount"/>: Anzahl der Vertex-IDs, die mindestens ein Punktpaar mit Abstand > 0 enthalten. D.h. 
/// <paramref name="MaxGapDistance"/>: größter Abstand zwischen zwei Punkten, die zu derselben Vertex-ID gehören.
/// </summary>
public sealed record VertexMap(int[] VertexOfPoint, int[] VertexPointOffsets, int[] VertexPointIndices,
    int GapVertexCount = 0, double MaxGapDistance = 0)
{
    public int VertexCount => VertexPointOffsets.Length - 1;

    public ReadOnlySpan<int> GetOriginalPoints(int vertex)
        => VertexPointIndices.AsSpan(VertexPointOffsets[vertex],
            VertexPointOffsets[vertex + 1] - VertexPointOffsets[vertex]);
}

/// <summary>
/// Die einzige geometrische Punkt-Deduplizierung der Pipeline. Sie arbeitet global auf allen
/// unveränderten Punkten eines BuildingParts und liefert ausschließlich eine Indexabbildung.
/// Koordinaten werden weder gemittelt noch gerundet, projiziert oder kopiert.
/// </summary>
public static class Deduplication
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct VoxelKey(long X, long Y, long Z);

    /// <summary>
    /// <para><strong>Deduplication:</strong></para>
    /// Gruppiert Punkte, die maximal <paramref name="tolerance"/> auseinanderliegen, in Cluster.
    /// <para>
    /// <strong>Phase 1:</strong> Punkte werden anhand ihrer ursprünglichen Position in Voxels gruppiert.
    /// Benachbarte Voxels werden für Punkte an Voxel-Grenzen mitgeprüft (14 Offsets statt 26 für Effizienz).
    /// </para>
    /// <para>
    /// <strong>Phase 2:</strong> Cluster-Zentren werden gerundet und Cluster mit identischem Rasterpunkt
    /// verbunden (sichert Korrektheit bei Punkten an Voxel-Grenzen).
    /// </para>
    /// <para>
    /// <strong>Ergebnis:</strong> Dichte, deterministische Vertex-IDs (sortiert nach kleinstem Cluster-Mitglied),
    /// vollständige Mitgliedschafts-Listen und Statistik über Cluster mit echten Lücken (>0 Abstand).
    /// Keine Originalkoordinaten werden als Repräsentanten verwendet – nur virtuelle Cluster-IDs.
    /// </para>
    /// </summary>
    public static bool TryCreateMapping(ReadOnlySpan<Vector256<double>> points, int decimals, double tolerance,
        out VertexMap mapping)
    {
        mapping = null!;
        if (points.IsEmpty || !double.IsFinite(tolerance) || tolerance <= 0)
            return false;

        int count = points.Length;
        double inverseTolerance = 1.0 / tolerance;
        double toleranceSquared = tolerance * tolerance;
        if (!double.IsFinite(inverseTolerance) || !double.IsFinite(toleranceSquared))
            return false;

        var parents = new int[count];
        var ranks = new byte[count];
        var voxelKeys = new VoxelKey[count];
        var voxels = new Dictionary<VoxelKey, List<int>>(count);

        for (int i = 0; i < count; i++)
        {
            var point = points[i];
            if (!(double.IsFinite(point[0]) && double.IsFinite(point[1]) && double.IsFinite(point[2])
                && TryVoxelCoordinate(point[0], inverseTolerance, out long x)
                && TryVoxelCoordinate(point[1], inverseTolerance, out long y)
                && TryVoxelCoordinate(point[2], inverseTolerance, out long z)))
                return false;

            parents[i] = i;
            var key = new VoxelKey(x, y, z);
            voxelKeys[i] = key;
            ref List<int>? bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(voxels, key, out bool exists);
            if (!exists) bucket = new List<int>(4);
            bucket!.Add(i);
        }

        // Center plus genau eine Haelfte der 26 Nachbarzellen: jedes ungeordnete Paar einmal.
        ReadOnlySpan<(int X, int Y, int Z)> neighborOffsets =
        [
            (0, 0, 0),
            (0, 0, 1), (0, 1, -1), (0, 1, 0), (0, 1, 1),
            (1, -1, -1), (1, -1, 0), (1, -1, 1),
            (1, 0, -1), (1, 0, 0), (1, 0, 1),
            (1, 1, -1), (1, 1, 0), (1, 1, 1),
        ];

        // Nebenbei Lücken-Statistik einsammeln (welche Punktpaare ECHTEN Abstand > 0 hatten, bevor sie
        // vereinigt wurden) -- dieselbe Vector256.Dot-Berechnung, die fuer die Union-Entscheidung ohnehin
        // noetig ist, wird spaeter fuer die Heilungsdokumentation (RE_B_POINTS_DEDUPLICATED) gebraucht.
        // Bewusst NUR aus dieser Schleife (nicht aus der zweiten, rasterbasierten Kollisions-Phase
        // unten): dort werden bereits gebildete CLUSTER anhand ihres gerundeten Mittelpunkts vereinigt,
        // ein einzelnes repraesentatives Punktpaar mit einem "echten" Abstand existiert dafuer nicht in
        // derselben direkten Form -- ein in der Praxis vernachlaessigbarer Rand, kein Korrektheitsproblem
        // fuer die Deduplizierung selbst (nur fuer die rein informative Lücken-Statistik).
        var hasGapAtPoint = new bool[count];
        double maxGapSquared = 0;
        for (int i = 0; i < count; i++)
        {
            var key = voxelKeys[i];
            for (int offsetIndex = 0; offsetIndex < neighborOffsets.Length; offsetIndex++)
            {
                var offset = neighborOffsets[offsetIndex];
                if (!voxels.TryGetValue(new VoxelKey(key.X + offset.X, key.Y + offset.Y, key.Z + offset.Z),
                    out var bucket))
                    continue;

                foreach (int candidate in CollectionsMarshal.AsSpan(bucket))
                {
                    if (offsetIndex == 0 && candidate <= i)
                        continue;
                    var difference = points[i] - points[candidate];
                    double distanceSquared = Vector256.Dot(difference, difference);
                    if (distanceSquared > toleranceSquared)
                        continue;
                    if (distanceSquared > 0)
                    {
                        hasGapAtPoint[i] = true;
                        hasGapAtPoint[candidate] = true;
                        if (distanceSquared > maxGapSquared) maxGapSquared = distanceSquared;
                    }
                    Union(i, candidate, parents, ranks);
                }
            }
        }

        // Zweite, interne Suchphase: Mittelpunkte dienen AUSSCHLIESSLICH dazu, Cluster zu finden,
        // die auf dieselbe Datenraster-Koordinate fallen. Es wird keine gemittelte Koordinate
        // gespeichert oder ausgegeben; vereinigt werden nur ihre virtuellen Identitäten.
        double scale = double.Exp10(Math.Clamp(decimals, 0, 9));
        var sums = new Vector256<double>[count];
        var clusterCounts = new int[count];
        for (int point = 0; point < count; point++)
        {
            int root = Find(point, parents);
            sums[root] += points[point];
            clusterCounts[root]++;
        }
        var clusterAtGridPoint = new Dictionary<(long X, long Y, long Z), int>();
        for (int root = 0; root < count; root++)
        {
            int clusterCount = clusterCounts[root];
            if (clusterCount == 0) continue;
            var rounded = Vector256.Round(sums[root] * (scale / clusterCount));
            if (!(TryLong(rounded[0], out long x) && TryLong(rounded[1], out long y)
                && TryLong(rounded[2], out long z)))
                return false;
            var key = (x, y, z);
            if (clusterAtGridPoint.TryGetValue(key, out int existingRoot))
                Union(root, existingRoot, parents, ranks);
            else
                clusterAtGridPoint.Add(key, root);
        }

        // Union-by-rank bestimmt nur die Laufzeit. Sichtbar werden dichte, rein virtuelle IDs,
        // deterministisch sortiert nach dem kleinsten Mitglied des Clusters.
        var minimumByRoot = new int[count];
        Array.Fill(minimumByRoot, int.MaxValue);
        for (int i = 0; i < count; i++)
        {
            int root = Find(i, parents);
            if (i < minimumByRoot[root]) minimumByRoot[root] = i;
        }

        var roots = new List<int>();
        for (int root = 0; root < count; root++)
            if (minimumByRoot[root] != int.MaxValue) roots.Add(root);
        roots.Sort((left, right) => minimumByRoot[left].CompareTo(minimumByRoot[right]));

        var vertexOfRoot = new int[count];
        Array.Fill(vertexOfRoot, -1);
        for (int vertex = 0; vertex < roots.Count; vertex++) vertexOfRoot[roots[vertex]] = vertex;

        var vertexOfPoint = new int[count];
        var vertexOffsets = new int[roots.Count + 1];
        var vertexHasGap = new bool[roots.Count];
        for (int i = 0; i < count; i++)
        {
            int vertex = vertexOfRoot[Find(i, parents)];
            vertexOfPoint[i] = vertex;
            vertexOffsets[vertex + 1]++;
            if (hasGapAtPoint[i]) vertexHasGap[vertex] = true;
        }
        for (int i = 1; i < vertexOffsets.Length; i++) vertexOffsets[i] += vertexOffsets[i - 1];

        int gapVertexCount = 0;
        foreach (bool gap in vertexHasGap)
            if (gap) gapVertexCount++;

        var members = new int[count];
        var writeOffsets = (int[])vertexOffsets.Clone();
        for (int point = 0; point < count; point++)
        {
            int vertex = vertexOfPoint[point];
            members[writeOffsets[vertex]++] = point;
        }
        mapping = new VertexMap(vertexOfPoint, vertexOffsets, members, gapVertexCount, Math.Sqrt(maxGapSquared));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryVoxelCoordinate(double coordinate, double inverseTolerance, out long result)
    {
        double scaled = Math.Floor(coordinate * inverseTolerance);
        if (scaled < long.MinValue + 1.0 || scaled > long.MaxValue - 1.0 || !double.IsFinite(scaled))
        {
            result = 0;
            return false;
        }
        result = (long)scaled;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryLong(double value, out long result)
    {
        if (!double.IsFinite(value) || value < -9.22e18 || value > 9.22e18)
        {
            result = 0;
            return false;
        }
        result = (long)value;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Find(int index, int[] parents)
    {
        int root = index;
        while (parents[root] != root) root = parents[root];
        while (parents[index] != index)
        {
            int next = parents[index];
            parents[index] = root;
            index = next;
        }
        return root;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Union(int left, int right, int[] parents, byte[] ranks)
    {
        int leftRoot = Find(left, parents);
        int rightRoot = Find(right, parents);
        if (leftRoot == rightRoot) return;
        if (ranks[leftRoot] < ranks[rightRoot]) parents[leftRoot] = rightRoot;
        else if (ranks[leftRoot] > ranks[rightRoot]) parents[rightRoot] = leftRoot;
        else { parents[rightRoot] = leftRoot; ranks[leftRoot]++; }
    }
}

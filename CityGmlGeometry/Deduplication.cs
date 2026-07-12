using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

/// <summary>
/// Globales Vertex-Welding (Deduplizierung) für 3D-Punktmengen.
/// Gedacht für den Einsatz pro Solid/BuildingPart, bevor Ring-, Polygon- und
/// Solid-Checks auf den resultierenden Indexsequenzen laufen.
///
/// Semantik-Hinweise:
/// - Das Welding ist TRANSITIV (Union-Find): A~B und B~C verschmilzt A und C,
///   auch wenn dist(A,C) > pointTolerance. Cluster-Durchmesser sind damit
///   prinzipiell unbeschränkt. Die Toleranz deshalb deutlich unter der
///   kürzesten legitimen Kantenlänge des Modells wählen.
/// - Die Ausgabekoordinaten werden RELATIV zum Bounding-Box-Minimum auf das
///   Gitter (10^-decimals) gerundet, d.h. sie liegen auf min + k·10^-decimals.
///   Zwei getrennt deduplizierte Punktmengen (verschiedene min) haben damit
///   inkompatible Gitter. Pro topologisch zusammenhängender Einheit (Solid)
///   genau einen Welding-Lauf verwenden.
/// - Die vierte Vektor-Komponente (W-Lane) wird vollständig ignoriert; die
///   Ausgabepunkte haben W = 0.
/// </summary>
public static class Deduplication
{
    /// <summary>Stack- oder Pool-gestützter Puffer: nutzt den übergebenen Stack-Speicher, wenn er ausreicht, sonst den <see cref="ArrayPool{T}"/> (per <see cref="Dispose"/> zurückzugeben).</summary>
    private readonly ref struct RentedBuffer<T>
    {
        private readonly T[]? _rentedArray;
        public Span<T> Span { get; }

        private RentedBuffer(Span<T> span, T[]? rentedArray)
        {
            Span = span;
            _rentedArray = rentedArray;
        }

        // Nutzt den übergebenen Stack-Speicher, wenn er ausreicht,
        // sonst den ArrayPool.
        public static RentedBuffer<T> Create(int length, Span<T> stackSpan)
        {
            if (length <= stackSpan.Length)
            {
                return new RentedBuffer<T>(stackSpan[..length], null);
            }

            var poolArray = ArrayPool<T>.Shared.Rent(length);
            return new RentedBuffer<T>(poolArray.AsSpan(0, length), poolArray);
        }

        public void Dispose()
        {
            if (_rentedArray != null)
            {
                ArrayPool<T>.Shared.Return(_rentedArray);
            }
        }
    }

    /// <summary>Disjoint-Set mit Pfadkompression + Union-by-Rank, für das transitive Vertex-Welding im Voxel-Grid.</summary>
    private sealed class UnionFind
    {
        private readonly int[] _parent;
        private readonly byte[] _rank;

        public UnionFind(int count)
        {
            _parent = new int[count];
            _rank = new byte[count];

            for (int i = 0; i < count; i++)
                _parent[i] = i;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Find(int x)
        {
            ref int parentRef = ref MemoryMarshal.GetArrayDataReference(_parent);
            return FindInternal(x, ref parentRef);
        }

        // Rekursive Variante mit voller Pfadkompression. Union-by-Rank hält
        // die Bäume vor der Kompression logarithmisch flach, die Stack-Tiefe
        // ist damit unkritisch.
        private static int FindInternal(int x, ref int parentRef)
        {
            int p = Unsafe.Add(ref parentRef, x);
            if (p == x) return x;

            int root = FindInternal(p, ref parentRef);
            Unsafe.Add(ref parentRef, x) = root;
            return root;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Union(int a, int b)
        {
            int rootA = Find(a);
            int rootB = Find(b);

            if (rootA == rootB)
                return;

            ref int parentRef = ref MemoryMarshal.GetArrayDataReference(_parent);
            ref byte rankRef = ref MemoryMarshal.GetArrayDataReference(_rank);

            ref byte rankA = ref Unsafe.Add(ref rankRef, rootA);
            ref byte rankB = ref Unsafe.Add(ref rankRef, rootB);

            if (rankA < rankB)
            {
                Unsafe.Add(ref parentRef, rootA) = rootB;
            }
            else if (rankA > rankB)
            {
                Unsafe.Add(ref parentRef, rootB) = rootA;
            }
            else
            {
                Unsafe.Add(ref parentRef, rootB) = rootA;
                rankA++;
            }
        }
    }

    /// <summary>Summe und Anzahl der Punkte eines Union-Find-Clusters, für die Schwerpunktbildung in Schritt 6.</summary>
    private struct ClusterAccumulator
    {
        public Vector256<double> Sum;
        public int Count;
    }

    /// <summary>Ganzzahlige Voxel-Koordinate (Grid-Zelle der Größe <c>pointTolerance</c>) als Dictionary-Schlüssel für die Nachbarschaftssuche.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly struct VoxelKey : IEquatable<VoxelKey>
    {
        public readonly long X;
        public readonly long Y;
        public readonly long Z;

        public VoxelKey(long x, long y, long z) => (X, Y, Z) = (x, y, z);

        public void Deconstruct(out long x, out long y, out long z) => (x, y, z) = (X, Y, Z);

        public bool Equals(VoxelKey other) => X == other.X && Y == other.Y && Z == other.Z;
        public override bool Equals(object? obj) => obj is VoxelKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
    }

    public static bool Deduplicate3d(
      Span<Vector256<double>> inputPoints, // werden um min reduziert
      int decimals,                        // Nachkommastellen für die Ausgabe (z.B. 3 = mm bei Meter-Einheiten)
      double pointTolerance,               // Welding-Toleranz; muss >= 10^-decimals sein
      Vector256<double> min,
      Vector256<double> max,
      out int[] mappingArray
  )
    {
        // Default-Rückgaben für den Fehlerfall
        mappingArray = [];

        // Parameter-Validierung: negative/nicht-finite Toleranz oder negative
        // decimals würden weiter unten stillschweigend Müll-Voxel erzeugen.
        if (inputPoints.IsEmpty) return false;
        if (!double.IsFinite(pointTolerance) || pointTolerance <= 0.0) return false;

        int n = inputPoints.Length;
        var range = max - min;
        double maxDelta = Math.Max(range[0], Math.Max(range[1], range[2]));
        if (maxDelta == 0) maxDelta = 1.0;

        // 2. Skalierung berechnen
        double scaleValue = double.Exp10(decimals);
        // Gebiet zu groß für die gewünschten Nachkommastellen -> Abbruch
        if (maxDelta * scaleValue > long.MaxValue)
        {
            return false;
        }
        var scale = Vector256.Create(scaleValue, scaleValue, scaleValue, 0.0);
        double invScaleValue = 1.0 / scaleValue;
        var invScale = Vector256.Create(invScaleValue, invScaleValue, invScaleValue, 0.0);

        double voxelScaleValue = 1.0 / pointTolerance;
        if (voxelScaleValue > scaleValue)
        {
            return false;
        }

        // 3. Punkte ins Voxel-Grid einsortieren (Koordinaten relativ zum
        //    BB-Minimum, damit sind alle Voxel-Koordinaten garantiert >= 0)
        var voxelGrid = new Dictionary<VoxelKey, List<int>>(n);
        using var voxelKeysBuffer = RentedBuffer<VoxelKey>.Create(n, stackalloc VoxelKey[128]);
        Span<VoxelKey> voxelKeys = voxelKeysBuffer.Span;

        var voxelScale = Vector256.Create(voxelScaleValue, voxelScaleValue, voxelScaleValue, 0.0);

        for (int i = 0; i < n; i++)
        {
            Vector256<double> p = inputPoints[i] - min;
            inputPoints[i] = p;

            var pr = Vector256.Floor(p * voxelScale);
            long vx = (long)pr.GetElement(0);
            long vy = (long)pr.GetElement(1);
            long vz = (long)pr.GetElement(2);

            var key = new VoxelKey(vx, vy, vz);
            voxelKeys[i] = key;

            // Ein einziger Dictionary-Lookup: findet oder erstellt den Slot
            ref List<int>? listRef = ref CollectionsMarshal.GetValueRefOrAddDefault(voxelGrid, key, out bool exists);
            if (!exists) listRef = new List<int>(4);
            listRef!.Add(i);
        }

        // 4. Nachbarschaftssuche + Union-Find
        var uf = new UnionFind(n);
        double toleranceSq = pointTolerance * pointTolerance;

        // Center-Voxel + 13 "positive" Nachbar-Richtungen. Das deckt die
        // Hälfte des 3x3x3-Würfels ab; die Gegenrichtungen sind redundant,
        // weil jedes ungeordnete Voxel-Paar so genau einmal besucht wird.
        // WICHTIG: Der Index-Guard (idx <= i) gilt NUR im Center-Voxel.
        // Bei den Nachbar-Voxeln wird jedes Punktpaar ohnehin nur einmal
        // betrachtet - ein Index-Guard dort würde Paare verlieren, bei denen
        // der Punkt mit dem kleineren Index im "positiven" Voxel liegt.
        ReadOnlySpan<(int dx, int dy, int dz)> neighborOffsets = [
            (0, 0, 0),  // Center - MUSS an Position 0 bleiben (siehe isCenter)
            (0, 0, 1), (0, 1, -1), (0, 1, 0), (0, 1, 1),
            (1, -1, -1), (1, -1, 0), (1, -1, 1),
            (1, 0, -1), (1, 0, 0), (1, 0, 1),
            (1, 1, -1), (1, 1, 0), (1, 1, 1)
        ];

        for (int i = 0; i < n; i++)
        {
            Vector256<double> p = inputPoints[i];
            var (vx, vy, vz) = voxelKeys[i];

            for (int nIdx = 0; nIdx < neighborOffsets.Length; nIdx++)
            {
                var (dx, dy, dz) = neighborOffsets[nIdx];
                bool isCenter = nIdx == 0;

                if (!voxelGrid.TryGetValue(new VoxelKey(vx + dx, vy + dy, vz + dz), out var voxelPoints))
                {
                    continue;
                }

                // Direkter Zugriff auf den zugrundeliegenden Span der Liste
                Span<int> pointsSpan = CollectionsMarshal.AsSpan(voxelPoints);

                for (int j = 0; j < pointsSpan.Length; j++)
                {
                    int idx = pointsSpan[j];

                    // Doppelprüfung nur im Center-Voxel möglich; dort reicht
                    // die Halbordnung über den Punktindex.
                    if (isCenter && idx <= i) continue;

                    // W-Lane nullen, es zählt nur die 3D-Distanz
                    Vector256<double> diff = (p - inputPoints[idx]).WithElement(3, 0.0);
                    double distSq = Vector256.Dot(diff, diff);

                    if (distSq <= toleranceSq) uf.Union(i, idx);
                }
            }
        }

        // 5. Cluster akkumulieren (Summe + Anzahl je Union-Find-Root)
        var clusters = new Dictionary<int, ClusterAccumulator>(n >> 1);

        for (int i = 0; i < n; i++)
        {
            int root = uf.Find(i);

            ref ClusterAccumulator clusterRef = ref CollectionsMarshal.GetValueRefOrAddDefault(clusters, root, out _);
            clusterRef.Sum += inputPoints[i];
            clusterRef.Count++;
        }

#if DEBUG
        {
            int largestClusterSize = 0;
            foreach (var kv in clusters)
            {
                largestClusterSize = Math.Max(largestClusterSize, kv.Value.Count);
            }
            Debug.WriteLine(
                $"Vertex Welding: " +
                $"Clusters={clusters.Count}, " +
                $"LargestCluster={largestClusterSize}");
        }
#endif

        // 6. Cluster-Schwerpunkte runden, Unique-Punkte und Root->UniqueId-Map aufbauen
        var integerPointLookup = new Dictionary<(long X, long Y, long Z), int>(clusters.Count);
        int uniquePointCount = 0;

        // Cache: UniqueId je Union-Find-Root (Roots liegen in [0, n))
        using var rootToUniqueIdBuffer = RentedBuffer<int>.Create(n, stackalloc int[256]);
        Span<int> rootToUniqueIdMap = rootToUniqueIdBuffer.Span;
        rootToUniqueIdMap.Fill(-1);

        foreach (var kv in clusters)
        {
            int root = kv.Key;
            var cluster = kv.Value;

            // Schwerpunkt bilden und aufs Gitter skalieren (ein Multiply)
            double invCount = 1.0 / cluster.Count;
            Vector256<double> avg = cluster.Sum * (invCount * scale);

            Vector256<double> rounded = Vector256.Round(avg);

            long x = (long)rounded.GetElement(0);
            long y = (long)rounded.GetElement(1);
            long z = (long)rounded.GetElement(2);

            var key = (x, y, z);

            // Cluster, deren Schwerpunkte auf denselben Gitterpunkt runden,
            // werden hier zusätzlich zusammengelegt (gewollt).
            ref int uniqueIdRef = ref CollectionsMarshal.GetValueRefOrAddDefault(integerPointLookup, key, out bool exists);

            if (!exists)
            {
                uniqueIdRef = uniquePointCount;
                uniquePointCount++;
            }

            rootToUniqueIdMap[root] = uniqueIdRef;
        }

        // 7. Finales Mapping: Original-Index -> Unique-Index
        mappingArray = new int[n];
        for (int i = 0; i < n; i++)
        {
            int root = uf.Find(i);
            mappingArray[i] = rootToUniqueIdMap[root];
        }

        return true;
    }



    /// <summary>
    /// Verschmilzt alle Punkte, deren (transitiver) Abstand kleiner oder gleich
    /// <paramref name="pointTolerance"/> ist, zu je einem eindeutigen Punkt
    /// (Cluster-Schwerpunkt, gerundet auf <paramref name="decimals"/>
    /// Nachkommastellen relativ zum Bounding-Box-Minimum).
    /// </summary>
    /// <returns>
    /// false bei leerer Eingabe, ungültigen Parametern oder wenn das Gebiet zu
    /// groß für die gewünschte Nachkommastellen-Auflösung ist.
    /// </returns>
    public static bool Deduplicate3dWithMean(
         ReadOnlySpan<Vector256<double>> inputPoints,
         int decimals,          // Nachkommastellen für die Ausgabe (z.B. 3 = mm bei Meter-Einheiten)
         double pointTolerance, // Welding-Toleranz; muss >= 10^-decimals sein
         out Vector256<double> min,
         out Vector256<double> max,
         out Vector256<double>[] uniquePoints,
         out int[] mappingArray
     )
    {
        // Default-Rückgaben für den Fehlerfall
        min = Vector256<double>.Zero;
        max = Vector256<double>.Zero;
        uniquePoints = [];
        mappingArray = [];

        // Parameter-Validierung: negative/nicht-finite Toleranz oder negative
        // decimals würden weiter unten stillschweigend Müll-Voxel erzeugen.
        if (inputPoints.IsEmpty) return false;
        if (decimals < 0) return false;
        if (!double.IsFinite(pointTolerance) || pointTolerance <= 0.0) return false;

        int n = inputPoints.Length;

        // 1. Bounding Box
        min = Vector256.Create(double.MaxValue, double.MaxValue, double.MaxValue, 0.0);
        max = Vector256.Create(double.MinValue, double.MinValue, double.MinValue, 0.0);

        for (int i = 0; i < n; i++)
        {
            min = Vector256.Min(min, inputPoints[i]);
            max = Vector256.Max(max, inputPoints[i]);
        }

        // Vierte Komponente strikt nullen (W-Lane der Eingabe wird ignoriert)
        min = min.WithElement(3, 0.0);
        max = max.WithElement(3, 0.0);

        var range = max - min;
        double maxDelta = Math.Max(range[0], Math.Max(range[1], range[2]));
        if (maxDelta == 0) maxDelta = 1.0;

        // 2. Skalierung berechnen
        double scaleValue = double.Exp10(decimals);
        // Gebiet zu groß für die gewünschten Nachkommastellen -> Abbruch
        if (maxDelta * scaleValue > long.MaxValue)
        {
            return false;
        }
        var scale = Vector256.Create(scaleValue, scaleValue, scaleValue, 0.0);
        double invScaleValue = 1.0 / scaleValue;
        var invScale = Vector256.Create(invScaleValue, invScaleValue, invScaleValue, 0.0);

        double voxelScaleValue = 1.0 / pointTolerance;
        // Toleranz feiner als das Rundungsgitter -> Verfahren nicht sinnvoll
        if (voxelScaleValue > scaleValue)
        {
            return false;
        }

        // 3. Punkte ins Voxel-Grid einsortieren (Koordinaten relativ zum
        //    BB-Minimum, damit sind alle Voxel-Koordinaten garantiert >= 0)
        var voxelGrid = new Dictionary<VoxelKey, List<int>>(n);
        using var voxelKeysBuffer = RentedBuffer<VoxelKey>.Create(n, stackalloc VoxelKey[128]);
        Span<VoxelKey> voxelKeys = voxelKeysBuffer.Span;

        var voxelScale = Vector256.Create(voxelScaleValue, voxelScaleValue, voxelScaleValue, 0.0);

        for (int i = 0; i < n; i++)
        {
            Vector256<double> p = inputPoints[i] - min;

            var pr = Vector256.Floor(p * voxelScale);
            long vx = (long)pr.GetElement(0);
            long vy = (long)pr.GetElement(1);
            long vz = (long)pr.GetElement(2);

            var key = new VoxelKey(vx, vy, vz);
            voxelKeys[i] = key;

            // Ein einziger Dictionary-Lookup: findet oder erstellt den Slot
            ref List<int>? listRef = ref CollectionsMarshal.GetValueRefOrAddDefault(voxelGrid, key, out bool exists);
            if (!exists) listRef = new List<int>(4);
            listRef!.Add(i);
        }

        // 4. Nachbarschaftssuche + Union-Find
        var uf = new UnionFind(n);
        double toleranceSq = pointTolerance * pointTolerance;

        // Center-Voxel + 13 "positive" Nachbar-Richtungen. Das deckt die
        // Hälfte des 3x3x3-Würfels ab; die Gegenrichtungen sind redundant,
        // weil jedes ungeordnete Voxel-Paar so genau einmal besucht wird.
        // WICHTIG: Der Index-Guard (idx <= i) gilt NUR im Center-Voxel.
        // Bei den Nachbar-Voxeln wird jedes Punktpaar ohnehin nur einmal
        // betrachtet - ein Index-Guard dort würde Paare verlieren, bei denen
        // der Punkt mit dem kleineren Index im "positiven" Voxel liegt.
        ReadOnlySpan<(int dx, int dy, int dz)> neighborOffsets = [
            (0, 0, 0),  // Center - MUSS an Position 0 bleiben (siehe isCenter)
            (0, 0, 1), (0, 1, -1), (0, 1, 0), (0, 1, 1),
            (1, -1, -1), (1, -1, 0), (1, -1, 1),
            (1, 0, -1), (1, 0, 0), (1, 0, 1),
            (1, 1, -1), (1, 1, 0), (1, 1, 1)
        ];

        for (int i = 0; i < n; i++)
        {
            Vector256<double> p = inputPoints[i];
            var (vx, vy, vz) = voxelKeys[i];

            for (int nIdx = 0; nIdx < neighborOffsets.Length; nIdx++)
            {
                var (dx, dy, dz) = neighborOffsets[nIdx];
                bool isCenter = nIdx == 0;

                if (!voxelGrid.TryGetValue(new VoxelKey(vx + dx, vy + dy, vz + dz), out var voxelPoints))
                {
                    continue;
                }

                // Direkter Zugriff auf den zugrundeliegenden Span der Liste
                Span<int> pointsSpan = CollectionsMarshal.AsSpan(voxelPoints);

                for (int j = 0; j < pointsSpan.Length; j++)
                {
                    int idx = pointsSpan[j];

                    // Doppelprüfung nur im Center-Voxel möglich; dort reicht
                    // die Halbordnung über den Punktindex.
                    if (isCenter && idx <= i) continue;

                    // W-Lane nullen, es zählt nur die 3D-Distanz
                    Vector256<double> diff = (p - inputPoints[idx]).WithElement(3, 0.0);
                    double distSq = Vector256.Dot(diff, diff);

                    if (distSq <= toleranceSq) uf.Union(i, idx);
                }
            }
        }

        // 5. Cluster akkumulieren (Summe + Anzahl je Union-Find-Root)
        var clusters = new Dictionary<int, ClusterAccumulator>(n >> 1);

        for (int i = 0; i < n; i++)
        {
            int root = uf.Find(i);

            ref ClusterAccumulator clusterRef = ref CollectionsMarshal.GetValueRefOrAddDefault(clusters, root, out _);
            clusterRef.Sum += inputPoints[i] - min;
            clusterRef.Count++;
        }

#if DEBUG
        {
            int largestClusterSize = 0;
            foreach (var kv in clusters)
            {
                largestClusterSize = Math.Max(largestClusterSize, kv.Value.Count);
            }
            Debug.WriteLine(
                $"Vertex Welding: " +
                $"Clusters={clusters.Count}, " +
                $"LargestCluster={largestClusterSize}");
        }
#endif

        // 6. Cluster-Schwerpunkte runden, Unique-Punkte und Root->UniqueId-Map aufbauen
        var integerPointLookup = new Dictionary<(long X, long Y, long Z), int>(clusters.Count);
        uniquePoints = new Vector256<double>[clusters.Count];
        int uniquePointCount = 0;

        // Cache: UniqueId je Union-Find-Root (Roots liegen in [0, n))
        using var rootToUniqueIdBuffer = RentedBuffer<int>.Create(n, stackalloc int[256]);
        Span<int> rootToUniqueIdMap = rootToUniqueIdBuffer.Span;
        rootToUniqueIdMap.Fill(-1);

        foreach (var kv in clusters)
        {
            int root = kv.Key;
            var cluster = kv.Value;

            // Schwerpunkt bilden und aufs Gitter skalieren (ein Multiply)
            double invCount = 1.0 / cluster.Count;
            Vector256<double> avg = cluster.Sum * (invCount * scale);

            Vector256<double> rounded = Vector256.Round(avg);

            long x = (long)rounded.GetElement(0);
            long y = (long)rounded.GetElement(1);
            long z = (long)rounded.GetElement(2);

            var key = (x, y, z);

            // Cluster, deren Schwerpunkte auf denselben Gitterpunkt runden,
            // werden hier zusätzlich zusammengelegt (gewollt).
            ref int uniqueIdRef = ref CollectionsMarshal.GetValueRefOrAddDefault(integerPointLookup, key, out bool exists);

            if (!exists)
            {
                uniqueIdRef = uniquePointCount;
                uniquePoints[uniquePointCount] = (Vector256.Create(x, y, z, 0.0) * invScale) + min;
                uniquePointCount++;
            }

            rootToUniqueIdMap[root] = uniqueIdRef;
        }

        // 7. Finales Mapping: Original-Index -> Unique-Index
        mappingArray = new int[n];
        for (int i = 0; i < n; i++)
        {
            int root = uf.Find(i);
            mappingArray[i] = rootToUniqueIdMap[root];
        }

        // Durch das Gitter-Zusammenlegen kann uniquePoints zu lang sein
        if (uniquePointCount != uniquePoints.Length)
        {
            Array.Resize(ref uniquePoints, uniquePointCount);
        }

        return true;
    }


    /// <summary>
    /// 2D-Gegenstück zu <see cref="Deduplicate3dWithMean"/>, identische Strategie (transitives
    /// Union-Find-Welding, Cluster-SCHWERPUNKT — keine „erster Punkt gewinnt"-Logik —, Rundung
    /// aufs Gitter, Zusammenlegen gleich gerundeter Cluster). Für den Design-Break M3
    /// (<c>SurfaceBuilder.TryProjectRawPointsOntoOwnPlane</c>): dedupliziert die 2D-Projektion der
    /// Rohpunkte einer Surface auf ihre (noch vorläufige) Ebene, bevor aus den reduzierten
    /// Repräsentanten die Ebene neu gefittet wird — verhindert, dass mehrfach digitalisierte
    /// (fast identische) Rohpunkte den ersten, groben Ebenen-Fit durch ihr doppeltes Gewicht
    /// verzerren.
    /// </summary>
    public static bool Deduplicate2d(
         ReadOnlySpan<Vector128<double>> inputPoints,
         int decimals,
         double pointTolerance,
         out Vector128<double> min,
         out Vector128<double>[] uniquePoints,
         out int[] mappingArray
     )
    {
        min = Vector128<double>.Zero;
        uniquePoints = [];
        mappingArray = [];

        if (inputPoints.IsEmpty) return false;
        if (decimals < 0) return false;
        if (!double.IsFinite(pointTolerance) || pointTolerance <= 0.0) return false;

        int n = inputPoints.Length;

        min = Vector128.Create(double.MaxValue, double.MaxValue);
        var max = Vector128.Create(double.MinValue, double.MinValue);
        for (int i = 0; i < n; i++)
        {
            min = Vector128.Min(min, inputPoints[i]);
            max = Vector128.Max(max, inputPoints[i]);
        }

        var range = max - min;
        double maxDelta = Math.Max(range[0], range[1]);
        if (maxDelta == 0) maxDelta = 1.0;

        double scaleValue = double.Exp10(decimals);
        if (maxDelta * scaleValue > long.MaxValue)
        {
            return false;
        }
        var scale = Vector128.Create(scaleValue, scaleValue);
        double invScaleValue = 1.0 / scaleValue;
        var invScale = Vector128.Create(invScaleValue, invScaleValue);

        double voxelScaleValue = 1.0 / pointTolerance;
        if (voxelScaleValue > scaleValue)
        {
            return false;
        }

        // 2D-Voxelgrid (Zellgröße = pointTolerance); Schlüssel als (x,y)-Tupel statt eigenem
        // Struct-Typ, da hier keine weitere Wiederverwendung außerhalb dieser Methode nötig ist.
        var voxelGrid = new Dictionary<(long X, long Y), List<int>>(n);
        var voxelKeys = new (long X, long Y)[n];
        var voxelScale = Vector128.Create(voxelScaleValue, voxelScaleValue);

        for (int i = 0; i < n; i++)
        {
            Vector128<double> p = inputPoints[i] - min;
            var pr = Vector128.Floor(p * voxelScale);
            long vx = (long)pr.GetElement(0);
            long vy = (long)pr.GetElement(1);
            var key = (vx, vy);
            voxelKeys[i] = key;

            ref List<int>? listRef = ref CollectionsMarshal.GetValueRefOrAddDefault(voxelGrid, key, out bool exists);
            if (!exists) listRef = new List<int>(4);
            listRef!.Add(i);
        }

        var uf = new UnionFind(n);
        double toleranceSq = pointTolerance * pointTolerance;

        // Halbe 2D-Nachbarschaft (Center + 4 "positive" Richtungen) deckt jedes ungeordnete
        // Voxel-Paar genau einmal ab — 2D-Analogon zu den 14 Richtungen in Deduplicate3dWithMean.
        ReadOnlySpan<(int dx, int dy)> neighborOffsets = [
            (0, 0), (1, 0), (0, 1), (1, 1), (1, -1)
        ];

        for (int i = 0; i < n; i++)
        {
            Vector128<double> p = inputPoints[i];
            var (vx, vy) = voxelKeys[i];

            for (int nIdx = 0; nIdx < neighborOffsets.Length; nIdx++)
            {
                var (dx, dy) = neighborOffsets[nIdx];
                bool isCenter = nIdx == 0;

                if (!voxelGrid.TryGetValue((vx + dx, vy + dy), out var voxelPoints))
                {
                    continue;
                }

                Span<int> pointsSpan = CollectionsMarshal.AsSpan(voxelPoints);
                for (int j = 0; j < pointsSpan.Length; j++)
                {
                    int idx = pointsSpan[j];
                    if (isCenter && idx <= i) continue;

                    Vector128<double> diff = p - inputPoints[idx];
                    double distSq = Vector128.Dot(diff, diff);
                    if (distSq <= toleranceSq) uf.Union(i, idx);
                }
            }
        }

        // Cluster akkumulieren (Summe + Anzahl je Union-Find-Root)
        var clusters = new Dictionary<int, (Vector128<double> Sum, int Count)>(n >> 1);
        for (int i = 0; i < n; i++)
        {
            int root = uf.Find(i);
            clusters.TryGetValue(root, out var acc);
            acc.Sum += inputPoints[i] - min;
            acc.Count++;
            clusters[root] = acc;
        }

        var integerPointLookup = new Dictionary<(long X, long Y), int>(clusters.Count);
        uniquePoints = new Vector128<double>[clusters.Count];
        int uniquePointCount = 0;

        var rootToUniqueIdMap = new int[n];
        Array.Fill(rootToUniqueIdMap, -1);

        foreach (var kv in clusters)
        {
            int root = kv.Key;
            var (sum, count) = kv.Value;

            double invCount = 1.0 / count;
            Vector128<double> avg = sum * (invCount * scale);
            Vector128<double> rounded = Vector128.Round(avg);

            long x = (long)rounded.GetElement(0);
            long y = (long)rounded.GetElement(1);
            var key = (x, y);

            ref int uniqueIdRef = ref CollectionsMarshal.GetValueRefOrAddDefault(integerPointLookup, key, out bool exists);
            if (!exists)
            {
                uniqueIdRef = uniquePointCount;
                uniquePoints[uniquePointCount] = (Vector128.Create((double)x, y) * invScale) + min;
                uniquePointCount++;
            }

            rootToUniqueIdMap[root] = uniqueIdRef;
        }

        mappingArray = new int[n];
        for (int i = 0; i < n; i++)
        {
            int root = uf.Find(i);
            mappingArray[i] = rootToUniqueIdMap[root];
        }

        if (uniquePointCount != uniquePoints.Length)
        {
            Array.Resize(ref uniquePoints, uniquePointCount);
        }

        return true;
    }
}

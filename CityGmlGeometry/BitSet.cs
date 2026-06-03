using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace CityGmlGeometry;

/// <summary>
/// Flexible Bitset-Implementierung mit UInt128-Array-Backing.
/// Unterstützt unbegrenzte Anzahl von Bits (skalierbar).
/// Count wird gecacht für O(1) Zugriff.
/// </summary>
public class BitSet : IEquatable<BitSet>
{
#if false
    private static long _totalSamples;
    private static long _totalSum;
    private static int _maxObservedValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordValue(int value)
    {
        Interlocked.Increment(ref _totalSamples);
        Interlocked.Add(ref _totalSum, value);

        // update max observed (lock-free CAS loop)
        int prev;
        do
        {
            prev = System.Threading.Volatile.Read(ref _maxObservedValue);
            if (value <= prev) break;
        }
        while (Interlocked.CompareExchange(ref _maxObservedValue, value, prev) != prev);
    }


    public static long CumulativeSampleCount => Interlocked.Read(ref _totalSamples);
    public static long CumulativeValueSum => Interlocked.Read(ref _totalSum);
    public static int CumulativeMaxValue => Volatile.Read(ref _maxObservedValue);
    public static double CumulativeAverageValue => CumulativeSampleCount == 0 ? 0.0 : (double)CumulativeValueSum / CumulativeSampleCount;


#endif



    private UInt128[] _chunks;
    private int _count; // Gecachter Bitcount

    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _count;
    }

    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _count == 0;
    }

    public bool Any
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _count > 0;
    }

    public BitSet()
    {
        _chunks = new UInt128[2]; // Initial: 256 Bits
        _count = 0;
    }

    public BitSet(int initialCapacityBits)
    {
        if (initialCapacityBits < 0)
            throw new ArgumentOutOfRangeException(nameof(initialCapacityBits), "Capacity must be non-negative.");

        // Ersetzt die langsame Division durch einen ultraschnellen Bit-Shift (>> 7 entspricht / 128)
        int chunkCount = (initialCapacityBits + 127) >> 7;

        // Mindestens 2 Chunks (256 Bits) beibehalten
        chunkCount = Math.Max(chunkCount, 2);

        _chunks = new UInt128[chunkCount];
        _count = 0; // Explizite Zuweisung (technisch Standard, aber gut für die Lesbarkeit)
    }

    private BitSet(UInt128[] chunks, int count)
    {
        _chunks = chunks;
        _count = count;
    }

    /// <summary>
    /// Sichert, dass genug Platz für den angegebenen Bit-Index vorhanden ist.
    /// </summary>
    private void EnsureCapacity(int bitIndex)
    {
        // Optimiert: Division durch Bit-Shift ersetzen
        int requiredChunks = (bitIndex >> 7) + 1;

        if (requiredChunks > _chunks.Length)
        {
            // Berechnet direkt die nächste benötigte Zweierpotenz ohne while-Schleife.
            // BitOperations.RoundUpToPowerOf2 arbeitet extrem schnell auf CPU-Ebene.
            int newCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)requiredChunks);

            // Verhindert, dass die Kapazität kleiner wird als die Verdopplung des aktuellen Arrays
            int doubleCurrent = _chunks.Length << 1; // entspricht _chunks.Length * 2
            if (newCapacity < doubleCurrent)
            {
                newCapacity = doubleCurrent;
            }

            Array.Resize(ref _chunks, newCapacity);
        }
    }

    /// <summary>
    /// Gibt die Anzahl der Chunks zurück, die tatsächlich verwendet werden.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetUsedChunks()
    {
        for (int i = _chunks.Length - 1; i >= 0; i--)
        {
            if (_chunks[i] != UInt128.Zero)
                return i + 1;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        Array.Clear(_chunks);
        _count = 0;
    }

    public bool Add(int bitIndex)
    {
        // Korrekter, schneller Range-Check für nicht-negative Zahlen
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

        // Optimiert: Shift statt Division (/128) und Bitmaske statt Modulo (%128)
        int chunkIndex = bitIndex >> 7;
        int bitPosition = bitIndex & 127;

        EnsureCapacity(bitIndex);

        UInt128 bitMask = UInt128.One << bitPosition;
        UInt128 oldValue = _chunks[chunkIndex];
        UInt128 newValue = oldValue | bitMask;

        if (oldValue != newValue)
        {
            _chunks[chunkIndex] = newValue;
            _count++;
            return true;
        }

        return false;
    }

    public bool Remove(int bitIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

        int chunkIndex = bitIndex >> 7;
        if (chunkIndex >= _chunks.Length)
            return false;

        int bitPosition = bitIndex & 127;
        UInt128 bitMask = UInt128.One << bitPosition;
        UInt128 oldValue = _chunks[chunkIndex];
        UInt128 newValue = oldValue & ~bitMask;

        if (oldValue != newValue)
        {
            _chunks[chunkIndex] = newValue;
            _count--;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int bitIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

        int chunkIndex = bitIndex >> 7;
        if (chunkIndex >= _chunks.Length)
            return false;

        // Blitzschneller Zugriff
        return (_chunks[chunkIndex] & (UInt128.One << (bitIndex & 127))) != UInt128.Zero;
    }

    public bool Overlaps(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int minChunks = Math.Min(_chunks.Length, other._chunks.Length);
        for (int i = 0; i < minChunks; i++)
        {
            if ((_chunks[i] & other._chunks[i]) != UInt128.Zero)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Vereinigung (OR) mit anderem BitSet (In-Place).
    /// </summary>
    public void UnionWith(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int otherLength = other._chunks.Length;
        if (otherLength == 0) return;

        // Kapazität direkt über Bit-Shift absichern (maxChunks * 128)
        int maxChunks = Math.Max(_chunks.Length, otherLength);
        EnsureCapacity((maxChunks << 7) - 1);

        // Spans holen, um Bounds-Checks in der Schleife komplett zu eliminieren
        Span<UInt128> dest = _chunks;
        ReadOnlySpan<UInt128> src = other._chunks;

        // Nur bis zur Länge des anderen Arrays laufen, da danach nur UInt128.Zero verodert würde
        for (int i = 0; i < src.Length; i++)
        {
            dest[i] |= src[i];
        }

        // Recount nutzt das optimierte PopCount-Muster
        RecalculateCount();
    }

    /// <summary>
    /// Erstellt eine neue Instanz mit der Vereinigung beider BitSets.
    /// </summary>
    public BitSet Union(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int chunksA = _chunks.Length;
        int chunksB = other._chunks.Length;
        int maxChunks = Math.Max(chunksA, chunksB);

        // Neues Set mit der Zielkapazität erstellen (maxChunks * 128)
        var result = new BitSet(maxChunks << 7);

        ReadOnlySpan<UInt128> spanA = _chunks;
        ReadOnlySpan<UInt128> spanB = other._chunks;
        Span<UInt128> dest = result._chunks;

        // Schritt 1: Das längere der beiden Sets direkt in das Ziel-Array kopieren
        if (chunksA >= chunksB)
        {
            spanA.CopyTo(dest);
            // Schritt 2: Nur die Elemente von B verodern (da B kürzer oder gleich lang ist)
            for (int i = 0; i < chunksB; i++)
            {
                dest[i] |= spanB[i];
            }
        }
        else
        {
            spanB.CopyTo(dest);
            // Schritt 2: Nur die Elemente von A verodern
            for (int i = 0; i < chunksA; i++)
            {
                dest[i] |= spanA[i];
            }
        }

        result.RecalculateCount();
        return result;
    }

    /// <summary>
    /// Erstellt eine neue Instanz mit der Schnittmenge.
    /// </summary>
    public BitSet Intersect(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int minChunks = Math.Min(_chunks.Length, other._chunks.Length);
        var result = new BitSet(minChunks << 7); // minChunks * 128

        // Erzeuge Spans für direkten Speicherzugriff ohne Bounds-Checks
        ReadOnlySpan<UInt128> sourceA = _chunks;
        ReadOnlySpan<UInt128> sourceB = other._chunks;
        Span<UInt128> dest = result._chunks;

        for (int i = 0; i < minChunks; i++)
        {
            dest[i] = sourceA[i] & sourceB[i];
        }

        result.RecalculateCount();
        return result;
    }

    /// <summary>
    /// Neuberechnet den Count durch Zählen aller gesetzten Bits.
    /// </summary>
    private void RecalculateCount()
    {
        _count = 0;
        foreach (var chunk in _chunks)
        {
            _count += (int)UInt128.PopCount(chunk);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetFirst(out int first)
    {
        // Span eliminiert sämtliche Bounds-Checks in der Schleife
        ReadOnlySpan<UInt128> chunks = _chunks;

        for (int i = 0; i < chunks.Length; i++)
        {
            UInt128 chunk = chunks[i];
            if (chunk != UInt128.Zero)
            {
                int tzc = (int)UInt128.TrailingZeroCount(chunk);
                first = (i << 7) + tzc;
                return true;
            }
        }

        first = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetLast(out int last)
    {
        ReadOnlySpan<UInt128> chunks = _chunks;

        // Von hinten nach vorne durchsuchen
        for (int i = chunks.Length - 1; i >= 0; i--)
        {
            UInt128 chunk = chunks[i];
            if (chunk != UInt128.Zero)
            {
                // Führende Nullen des 128-Bit-Blocks zählen
                int lzc = (int)UInt128.LeadingZeroCount(chunk);

                // Höchstes gesetztes Bit im aktuellen Chunk berechnen
                // (127 ist das am weitesten links stehende Bit in einem UInt128)
                int highestBitInChunk = 127 - lzc;

                // i << 7 entspricht i * 128
                last = (i << 7) + highestBitInChunk;
                return true;
            }
        }

        last = -1;
        return false;
    }

    public int CopyTo(Span<int> destination)
    {
        if (destination.Length < _count)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        int index = 0;
        ReadOnlySpan<UInt128> chunks = _chunks;

        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
        {
            UInt128 chunk = chunks[chunkIndex];
            int baseBitIndex = chunkIndex << 7; // Ersetzt chunkIndex * 128

            while (chunk != UInt128.Zero)
            {
                int tzc = (int)UInt128.TrailingZeroCount(chunk);
                destination[index++] = baseBitIndex + tzc;
                chunk &= chunk - UInt128.One; // BLSR
            }
        }

        return _count;
    }

    public int[] ToArray()
    {
        if (_count == 0)
            return [];

        int[] array = new int[_count];
        CopyTo(array);
        return array;
    }

    public BitSet128Enumerator GetEnumerator() => new(this);

    public ref struct BitSet128Enumerator
    {
        private readonly UInt128[] _chunks;
        private int _chunkIndex;
        private UInt128 _currentChunk;
        private int _current;

        internal BitSet128Enumerator(BitSet set)
        {
            _chunks = set._chunks; // Lokaler Cache des Arrays
            _chunkIndex = 0;
            _current = -1;
            _currentChunk = _chunks.Length > 0 ? _chunks[0] : UInt128.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (_currentChunk == UInt128.Zero)
            {
                _chunkIndex++;
                if (_chunkIndex >= _chunks.Length)
                    return false;

                _currentChunk = _chunks[_chunkIndex];
            }

            // Nutzt TZO und BLSR
            int tzc = (int)UInt128.TrailingZeroCount(_currentChunk);
            _current = (_chunkIndex << 7) + tzc; // i * 128 wird zu i << 7
            _currentChunk &= _currentChunk - UInt128.One;
            return true;
        }

        public readonly int Current => _current;
    }

    public BitSet128UnsetEnumerator EnumerateUnset(int limit)
    {
        if (limit < 0)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be non-negative.");
        return new BitSet128UnsetEnumerator(this, limit);
    }

    public ref struct BitSet128UnsetEnumerator
    {
        private readonly UInt128[] _chunks;
        private readonly int _limit;
        private int _current;
        private int _chunkIndex;
        private UInt128 _currentChunk;

        internal BitSet128UnsetEnumerator(BitSet set, int limit)
        {
            _chunks = set._chunks;
            _limit = limit;
            _current = -1;
            _chunkIndex = 0;

            if (_chunks.Length > 0)
            {
                _currentChunk = ~_chunks[0];
                int chunkBits = Math.Min(128, limit);
                if (chunkBits < 128)
                {
                    _currentChunk &= (UInt128.One << chunkBits) - UInt128.One;
                }
            }
            else
            {
                InitVirtualChunk();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InitVirtualChunk()
        {
            int baseBitIndex = _chunkIndex << 7;
            int remainingBits = _limit - baseBitIndex;
            if (remainingBits > 0)
            {
                _currentChunk = (UInt128.One << Math.Min(remainingBits, 128)) - UInt128.One;
            }
            else
            {
                _currentChunk = UInt128.Zero;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (true)
            {
                if (_currentChunk != UInt128.Zero)
                {
                    int tzc = (int)UInt128.TrailingZeroCount(_currentChunk);
                    int bitIndex = (_chunkIndex << 7) + tzc; // Multiplikation zu Shift optimiert

                    if (bitIndex >= _limit)
                        return false;

                    _current = bitIndex;
                    _currentChunk &= _currentChunk - UInt128.One; // BLSR
                    return true;
                }

                _chunkIndex++;
                int nextBaseBitIndex = _chunkIndex << 7;
                if (nextBaseBitIndex >= _limit)
                    return false;

                if (_chunkIndex < _chunks.Length)
                {
                    _currentChunk = ~_chunks[_chunkIndex];

                    int remainingBits = _limit - nextBaseBitIndex;
                    if (remainingBits < 128)
                    {
                        _currentChunk &= (UInt128.One << remainingBits) - UInt128.One;
                    }
                }
                else
                {
                    // Wichtig: Direkt den virtuellen Chunk initialisieren
                    // Falls dieser abgearbeitet ist, bricht die Schleife beim nächsten Durchlauf ab
                    InitVirtualChunk();
                    if (_currentChunk == UInt128.Zero)
                        return false;
                }
            }
        }

        public readonly int Current => _current;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(BitSet? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (_count != other._count) return false;

        // Phasen-Vergleich: Garantiert SIMD-Vektorisierung durch den JIT-Compiler (.NET 10)
        ReadOnlySpan<UInt128> spanThis = _chunks;
        ReadOnlySpan<UInt128> spanOther = other._chunks;

        int minLength = Math.Min(spanThis.Length, spanOther.Length);

        // Blitzschneller nativer Speichervergleich für den gemeinsamen Teil
        if (!spanThis[..minLength].SequenceEqual(spanOther[..minLength]))
            return false;

        // Überhang validieren (muss komplett Zero sein)
        if (spanThis.Length > minLength)
        {
            foreach (var chunk in spanThis[minLength..])
            {
                if (chunk != UInt128.Zero) return false;
            }
        }
        else if (spanOther.Length > minLength)
        {
            foreach (var chunk in spanOther[minLength..])
            {
                if (chunk != UInt128.Zero) return false;
            }
        }

        return true;
    }
    public override bool Equals(object? obj) => Equals(obj as BitSet);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode()
    {
        var hash = new HashCode();
        int usedChunks = GetUsedChunks();

        // Lokale Referenz für optimierte CPU-Pipeline
        ReadOnlySpan<UInt128> chunks = _chunks;
        for (int i = 0; i < usedChunks; i++)
        {
            hash.Add(chunks[i]);
        }
        hash.Add(_count);
        return hash.ToHashCode();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(BitSet? left, BitSet? right)
    {
        return ReferenceEquals(left, right) || (left is not null && right is not null && left.Equals(right));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(BitSet? left, BitSet? right) => !(left == right);

    public override string ToString()
    {
        if (_count == 0)
            return "{}";

        // Kapazität grob vorab schätzen, um Reallokationen des StringBuilders zu verhindern.
        // Pro gesetztem Bit rechnen wir im Schnitt mit ~5 Zeichen (Zahl + Komma + Leerzeichen) + Klammern.
        int estimatedCapacity = (_count * 5) + 4;
        var sb = new System.Text.StringBuilder(estimatedCapacity);
        sb.Append("{ ");

        ReadOnlySpan<UInt128> chunks = _chunks;
        bool isFirst = true;

        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
        {
            UInt128 chunk = chunks[chunkIndex];
            if (chunk == UInt128.Zero) continue;

            int baseBitIndex = chunkIndex << 7; // entspricht chunkIndex * 128

            while (chunk != UInt128.Zero)
            {
                int tzc = (int)UInt128.TrailingZeroCount(chunk);
                int bitIndex = baseBitIndex + tzc;

                if (!isFirst)
                {
                    sb.Append(", ");
                }
                else
                {
                    isFirst = false;
                }

                // ISpanFormattable wird in .NET automatisch genutzt, um Int32 allokationsfrei anzuhängen
                sb.Append(bitIndex);

                chunk &= chunk - UInt128.One; // BLSR: Löscht das niedrigste gesetzte Bit
            }
        }

        sb.Append(" }");
        return sb.ToString();
    }
}

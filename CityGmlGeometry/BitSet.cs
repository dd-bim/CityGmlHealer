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
    private ulong[] _chunks;
    private int _count; // Gecachter Bitcount (PopCount)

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
        // Initial: 4 Chunks à 64 Bits = 256 Bits (entspricht exakt deinen 2 UInt128 Chunks)
        _chunks = new ulong[4];
        _count = 0;
    }

    public BitSet(int initialCapacityBits)
    {
        if (initialCapacityBits < 0)
            throw new ArgumentOutOfRangeException(nameof(initialCapacityBits), "Capacity must be non-negative.");

        // Ersetzt die Division durch 64 mit einem ultraschnellen Bit-Shift (>> 6)
        int chunkCount = (initialCapacityBits + 63) >> 6;

        // Mindestens 4 Chunks beibehalten, um die 256 Bits deiner vorherigen Basis zu garantieren
        chunkCount = Math.Max(chunkCount, 4);

        _chunks = new ulong[chunkCount];
        _count = 0;
    }

    // --- Hocheffiziente Kernmethoden für den Kanten-Algorithmus ---

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool IsSet(int index)
    {
        // Da das Array dynamisch wachsen kann, sichern wir es ab 
        // (oder du vergrößerst es im Set-Schritt automatisch)
        int chunkIdx = index >> 6;
        return index >= 0 && chunkIdx < _chunks.Length && (_chunks[chunkIdx] & (1UL << (index & 63))) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Set(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        int chunkIdx = index >> 6;

        // Dynamisches Wachstum (falls nötig), analog zu deiner alten Logik
        if (chunkIdx >= _chunks.Length) EnsureCapacity(index + 1);

        ulong mask = 1UL << (index & 63);
        ulong current = _chunks[chunkIdx];

        // Nur wenn das Bit noch nicht gesetzt war, erhöhen wir den cached Count
        // Das geschieht komplett branchless (ohne if)!
        _count += (int)(((~current & mask) >> (index & 63)) & 1UL);

        _chunks[chunkIdx] = current | mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Unset(int index)
    {
        int chunkIdx = index >> 6;
        if (index < 0 || chunkIdx >= _chunks.Length) return;

        ulong mask = 1UL << (index & 63);
        ulong current = _chunks[chunkIdx];

        // Reduziere den Count branchless, falls das Bit gesetzt war
        _count -= (int)(((current & mask) >> (index & 63)) & 1UL);

        _chunks[chunkIdx] = current & ~mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void EnsureCapacity(int bitIndex)
    {
        // Anpassung: Division durch 64 via Bit-Shift (>> 6 statt >> 7)
        int requiredChunks = (bitIndex >> 6) + 1;

        if (requiredChunks > _chunks.Length)
        {
            // Deine geniale RoundUp-Logik bleibt voll erhalten!
            int newCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)requiredChunks);

            // Verdopplungs-Schutz via Bit-Shift (<< 1 entspricht * 2)
            int doubleCurrent = _chunks.Length << 1;
            if (newCapacity < doubleCurrent)
            {
                newCapacity = doubleCurrent;
            }

            // Array hocheffizient vergrößern
            Array.Resize(ref _chunks, newCapacity);
        }
    }

    public BitSet Clone()
    {
        var chunks = new ulong[_chunks.Length];
        _chunks.AsSpan().CopyTo(chunks);
        return new(chunks, _count);
    }

    private BitSet(ulong[] chunks, int count)
    {
        _chunks = chunks;
        _count = count;
    }

    /// <summary>
    /// Gibt die Anzahl der Chunks zurück, die tatsächlich verwendet werden.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetUsedChunks()
    {
        for (int i = _chunks.Length - 1; i >= 0; i--)
        {
            if (_chunks[i] != 0UL)
                return i + 1;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void RecalculateCount()
    {
        int count = 0;
        ReadOnlySpan<ulong> chunks = _chunks;

        for (int i = 0; i < chunks.Length; i++)
        {
            // Nutzt direkt die POPCNT-Instruktion der CPU (1 Taktzyklus pro ulong)
            count += BitOperations.PopCount(chunks[i]);
        }

        _count = count;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        if (_count == 0) return;
        Array.Clear(_chunks);
        _count = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Add(int bitIndex)
    {
        // Nutzt die hocheffiziente .NET Exception-Validierung
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

        // Division durch 64 via Shift (>> 6) und Modulo via Bitmaske (& 63)
        int chunkIndex = bitIndex >> 6;
        int bitPosition = bitIndex & 63;

        EnsureCapacity(bitIndex);

        ulong bitMask = 1UL << bitPosition;
        ulong oldValue = _chunks[chunkIndex];
        ulong newValue = oldValue | bitMask;

        // Wenn sich der Wert geändert hat, war das Bit vorher 0
        if (oldValue != newValue)
        {
            _chunks[chunkIndex] = newValue;
            _count++;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Remove(int bitIndex)
    {
        int chunkIndex = bitIndex >> 6;
        if (bitIndex < 0 || chunkIndex >= _chunks.Length)
            return false;

        int bitPosition = bitIndex & 63;
        ulong bitMask = 1UL << bitPosition;
        ulong oldValue = _chunks[chunkIndex];
        ulong newValue = oldValue & ~bitMask;

        // Wenn sich der Wert geändert hat, war das Bit vorher 1
        if (oldValue != newValue)
        {
            _chunks[chunkIndex] = newValue;
            _count--;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Contains(int bitIndex)
    {
        int chunkIndex = bitIndex >> 6;
        if (bitIndex < 0 || chunkIndex >= _chunks.Length)
            return false;

        // Extrem schneller, registerbasierter Bit-Test
        return (_chunks[chunkIndex] & (1UL << (bitIndex & 63))) != 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Overlaps(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        // Ein Overlap kann logischerweise nur in der Schnittmenge der Array-Längen stattfinden
        int minChunks = Math.Min(_chunks.Length, other._chunks.Length);

        for (int i = 0; i < minChunks; i++)
        {
            if ((_chunks[i] & other._chunks[i]) != 0UL)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Vereinigung (OR) mit anderem BitSet (In-Place).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void UnionWith(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int otherLength = other._chunks.Length;
        if (otherLength == 0) return;

        int maxChunks = Math.Max(_chunks.Length, otherLength);

        // Anpassung: Kapazität über 64er Bit-Shift absichern (maxChunks * 64)
        EnsureCapacity((maxChunks << 6) - 1);

        // Spans holen eliminiert Bounds-Checks in der Schleife
        Span<ulong> dest = _chunks;
        ReadOnlySpan<ulong> src = other._chunks;

        // Nur bis zur Länge des anderen Arrays laufen
        for (int i = 0; i < src.Length; i++)
        {
            dest[i] |= src[i];
        }

        // Nutzt das hardware-beschleunigte Recount
        RecalculateCount();
    }

    /// <summary>
    /// Erstellt eine neue Instanz mit der Vereinigung beider BitSets.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public BitSet Union(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int chunksA = _chunks.Length;
        int chunksB = other._chunks.Length;
        int maxChunks = Math.Max(chunksA, chunksB);

        // Anpassung: Neues Set mit Zielkapazität erstellen (maxChunks * 64)
        var result = new BitSet(maxChunks << 6);

        ReadOnlySpan<ulong> spanA = _chunks;
        ReadOnlySpan<ulong> spanB = other._chunks;
        Span<ulong> dest = result._chunks;

        // Schritt 1: Das längere der beiden Sets direkt via hocheffizientem SIMD-Memcpy kopieren
        if (chunksA >= chunksB)
        {
            spanA.CopyTo(dest);
            // Schritt 2: Nur die Elemente von B verodern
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
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public BitSet Intersect(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        int minChunks = Math.Min(_chunks.Length, other._chunks.Length);

        // Anpassung: minChunks * 64 via Shift (<< 6)
        var result = new BitSet(minChunks << 6);

        ReadOnlySpan<ulong> sourceA = _chunks;
        ReadOnlySpan<ulong> sourceB = other._chunks;
        Span<ulong> dest = result._chunks;

        // .NET 10 kann diese Verundung über die zusammenhängenden ulong-Spans 
        // bei vorhandener Hardware (AVX2/AVX-512) perfekt vektorisieren.
        for (int i = 0; i < minChunks; i++)
        {
            dest[i] = sourceA[i] & sourceB[i];
        }

        result.RecalculateCount();
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetFirst(out int first)
    {
        ReadOnlySpan<ulong> chunks = _chunks;

        for (int i = 0; i < chunks.Length; i++)
        {
            ulong chunk = chunks[i];
            if (chunk != 0UL)
            {
                // Nativer x64 TZCNT Hardware-Befehl (1 Taktzyklus)
                int tzc = BitOperations.TrailingZeroCount(chunk);

                // i << 6 entspricht i * 64
                first = (i << 6) + tzc;
                return true;
            }
        }

        first = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetAndRemoveFirst(out int first)
    {
        Span<ulong> chunks = _chunks;

        for (int i = 0; i < chunks.Length; i++)
        {
            ulong chunk = chunks[i];
            if (chunk != 0UL)
            {
                int tzc = BitOperations.TrailingZeroCount(chunk);
                first = (i << 6) + tzc;

                // Dein genialer BLSR (Bit Least Significant Bit Reset) Trick:
                // Löscht das am weitesten rechts stehende gesetzte Bit direkt im Register.
                chunks[i] = chunk & (chunk - 1);
                _count--;
                return true;
            }
        }

        first = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetLast(out int last)
    {
        ReadOnlySpan<ulong> chunks = _chunks;

        // Von hinten nach vorne durchsuchen
        for (int i = chunks.Length - 1; i >= 0; i--)
        {
            ulong chunk = chunks[i];
            if (chunk != 0UL)
            {
                // Nativer x64 LZCNT Hardware-Befehl (1 Taktzyklus)
                int lzc = BitOperations.LeadingZeroCount(chunk);

                // Höchstes gesetztes Bit im aktuellen Chunk berechnen
                // (63 ist das am weitesten links stehende Bit in einem ulong)
                int highestBitInChunk = 63 - lzc;

                // i << 6 entspricht i * 64
                last = (i << 6) + highestBitInChunk;
                return true;
            }
        }

        last = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetAndRemoveLast(out int last)
    {
        Span<ulong> chunks = _chunks;

        for (int i = chunks.Length - 1; i >= 0; i--)
        {
            ulong chunk = chunks[i];
            if (chunk != 0UL)
            {
                int lzc = BitOperations.LeadingZeroCount(chunk);
                int highestBitInChunk = 63 - lzc;
                last = (i << 6) + highestBitInChunk;

                // Das höchste gesetzte Bit effizient löschen:
                // Erzeugt eine Maske für alle Bits UNTERHALB des höchsten Bits.
                // Hinweis: Wenn highestBitInChunk == 63 ist, würde (1UL << 64) zu einem 
                // Überlauf führen. Deswegen nutzen wir eine sichere bitweise Maskierung.
                ulong mask = highestBitInChunk == 63 ? 0x7FFFFFFFFFFFFFFFUL : (1UL << highestBitInChunk) - 1;
                chunks[i] = chunk & mask;

                _count--;
                return true;
            }
        }

        last = -1;
        return false;
    }

    /// <summary>
    /// Kopiert alle gesetzten Bit-Indizes hocheffizient in einen Ziel-Span.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public int CopyTo(Span<int> destination)
    {
        if (destination.Length < _count)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        int index = 0;
        ReadOnlySpan<ulong> chunks = _chunks;

        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
        {
            ulong chunk = chunks[chunkIndex];

            // Anpassung: chunkIndex * 64 via Shift (<< 6)
            int baseBitIndex = chunkIndex << 6;

            // Schleife läuft nur so oft, wie tatsächlich Bits im Chunk gesetzt sind!
            while (chunk != 0UL)
            {
                // Nativer x64 TZCNT-Befehl
                int tzc = BitOperations.TrailingZeroCount(chunk);

                // Index berechnen und branchless in den Span schreiben
                destination[index++] = baseBitIndex + tzc;

                // BLSR-Trick auf CPU-Ebene: Löscht das kleinste gesetzte Bit
                chunk &= chunk - 1UL;
            }
        }

        return _count;
    }

    /// <summary>
    /// Konvertiert das BitSet in ein int-Array mit allen gesetzten Indizes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int[] ToArray()
    {
        if (_count == 0)
            return [];

        // Exakte Allokation ohne Speicherverschwendung dank gecachtem _count
        int[] array = new int[_count];
        CopyTo(array);
        return array;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BitSetEnumerator GetEnumerator() => new(this);

    public ref struct BitSetEnumerator
    {
        private readonly ulong[] _chunks;
        private int _chunkIndex;
        private ulong _currentChunk;
        private int _current;

        internal BitSetEnumerator(BitSet set)
        {
            _chunks = set._chunks; // Lokaler Cache des internen Arrays für schnellen Zugriff
            _chunkIndex = 0;
            _current = -1;
            // Falls das Array leer ist, initialisieren wir mit 0UL
            _currentChunk = _chunks.Length > 0 ? _chunks[0] : 0UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public bool MoveNext()
        {
            // Überspringe leere Chunks hocheffizient
            while (_currentChunk == 0UL)
            {
                _chunkIndex++;
                if (_chunkIndex >= _chunks.Length)
                    return false;

                _currentChunk = _chunks[_chunkIndex];
            }

            // Nativer x64 TZCNT Hardware-Befehl (1 Taktzyklus)
            int tzc = BitOperations.TrailingZeroCount(_currentChunk);

            // Anpassung: chunkIndex * 64 via Shift (<< 6 statt << 7)
            _current = (_chunkIndex << 6) + tzc;

            // BLSR-Trick auf CPU-Ebene: Löscht das kleinste gesetzte Bit für den nächsten Durchlauf
            _currentChunk &= _currentChunk - 1UL;
            return true;
        }

        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }

    public BitSetUnsetEnumerator EnumerateUnset(int limit)
    {
        return limit < 0
            ? throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be non-negative.")
            : new BitSetUnsetEnumerator(this, limit);
    }

    public ref struct BitSetUnsetEnumerator
    {
        private readonly ulong[] _chunks;
        private readonly int _limit;
        private int _current;
        private int _chunkIndex;
        private ulong _currentChunk;

        internal BitSetUnsetEnumerator(BitSet set, int limit)
        {
            _chunks = set._chunks;
            _limit = limit;
            _current = -1;
            _chunkIndex = 0;

            if (_chunks.Length > 0)
            {
                // Invertiere den echten Chunk, um die 0-Bits zu 1-Bits zu machen
                _currentChunk = ~_chunks[0];
                int chunkBits = Math.Min(64, limit);
                if (chunkBits < 64)
                {
                    _currentChunk &= (1UL << chunkBits) - 1UL;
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
            int baseBitIndex = _chunkIndex << 6; // chunkIndex * 64
            int remainingBits = _limit - baseBitIndex;

            // Sichere Maskierung für ulong (verhindert ulong-Überlauf bei genau 64 verbleibenden Bits)
            _currentChunk = remainingBits > 0
                ? (remainingBits >= 64 ? ulong.MaxValue : (1UL << remainingBits) - 1UL)
                : 0UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public bool MoveNext()
        {
            while (true)
            {
                if (_currentChunk != 0UL)
                {
                    // Nativer x64 TZCNT Hardware-Befehl
                    int tzc = BitOperations.TrailingZeroCount(_currentChunk);
                    int bitIndex = (_chunkIndex << 6) + tzc;

                    if (bitIndex >= _limit)
                        return false;

                    _current = bitIndex;
                    _currentChunk &= _currentChunk - 1UL; // BLSR
                    return true;
                }

                _chunkIndex++;
                int nextBaseBitIndex = _chunkIndex << 6;
                if (nextBaseBitIndex >= _limit)
                    return false;

                if (_chunkIndex < _chunks.Length)
                {
                    // Invertiere den nächsten echten Chunk
                    _currentChunk = ~_chunks[_chunkIndex];

                    int remainingBits = _limit - nextBaseBitIndex;
                    if (remainingBits < 64)
                    {
                        _currentChunk &= (1UL << remainingBits) - 1UL;
                    }
                }
                else
                {
                    // Virtuellen reinen 0-Bit-Bereich (jetzt 1-Bit-Bereich) initialisieren
                    InitVirtualChunk();
                    if (_currentChunk == 0UL)
                        return false;
                }
            }
        }

        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Equals(BitSet? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (_count != other._count) return false; // Schneller O(1) Vorab-Check

        ReadOnlySpan<ulong> spanThis = _chunks;
        ReadOnlySpan<ulong> spanOther = other._chunks;

        int minLength = Math.Min(spanThis.Length, spanOther.Length);

        // Phase 1: Vektorisierter SIMD-Vergleich des gemeinsamen Bereichs (Hardware-Accelerated)
        if (!spanThis[..minLength].SequenceEqual(spanOther[..minLength]))
            return false;

        // Phase 2: Überhang validieren (muss komplett 0UL sein)
        if (spanThis.Length > minLength)
        {
            // .NET 10 optimiert diese Schleife extrem scharf
            ReadOnlySpan<ulong> remainder = spanThis[minLength..];
            for (int i = 0; i < remainder.Length; i++)
            {
                if (remainder[i] != 0UL) return false;
            }
        }
        else if (spanOther.Length > minLength)
        {
            ReadOnlySpan<ulong> remainder = spanOther[minLength..];
            for (int i = 0; i < remainder.Length; i++)
            {
                if (remainder[i] != 0UL) return false;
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
        ReadOnlySpan<ulong> chunks = _chunks;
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

        // Verwende den Handler direkt als Stack-Variable (ref struct)
        // Parameter 1: Die Länge der statischen Texte ("{ ", ", ", " }")
        // Parameter 2: Die Anzahl der einzufügenden Variablen (_count)
        var handler = new DefaultInterpolatedStringHandler(4 + (_count * 2), _count);

        handler.AppendLiteral("{ ");

        ReadOnlySpan<ulong> chunks = _chunks;
        bool isFirst = true;

        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
        {
            ulong chunk = chunks[chunkIndex];
            if (chunk == 0UL) continue;

            // Anpassung an ulong-Layout: Shift um 6 (chunkIndex * 64)
            int baseBitIndex = chunkIndex << 6;

            while (chunk != 0UL)
            {
                int tzc = BitOperations.TrailingZeroCount(chunk);
                int bitIndex = baseBitIndex + tzc;

                if (!isFirst)
                {
                    handler.AppendLiteral(", ");
                }
                else
                {
                    isFirst = false;
                }

                // Expliziter Aufruf der Int32-Überladung löst den Fehler CS9244 sofort auf!
                // Schreibt die Zahl absolut allokationsfrei direkt in den internen char-Puffer.
                handler.AppendFormatted(bitIndex);

                // BLSR-Trick auf CPU-Ebene
                chunk &= chunk - 1UL;
            }
        }

        handler.AppendLiteral(" }");

        // Der Handler baut am Ende direkt den finalen String, ohne temporären Heap-Müll
        return handler.ToStringAndClear();
    }


}



//public class BitSet : IEquatable<BitSet>
//{
//#if false
//    private static long _totalSamples;
//    private static long _totalSum;
//    private static int _maxObservedValue;

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    private static void RecordValue(int value)
//    {
//        Interlocked.Increment(ref _totalSamples);
//        Interlocked.Add(ref _totalSum, value);

//        // update max observed (lock-free CAS loop)
//        int prev;
//        do
//        {
//            prev = System.Threading.Volatile.Read(ref _maxObservedValue);
//            if (value <= prev) break;
//        }
//        while (Interlocked.CompareExchange(ref _maxObservedValue, value, prev) != prev);
//    }


//    public static long CumulativeSampleCount => Interlocked.Read(ref _totalSamples);
//    public static long CumulativeValueSum => Interlocked.Read(ref _totalSum);
//    public static int CumulativeMaxValue => Volatile.Read(ref _maxObservedValue);
//    public static double CumulativeAverageValue => CumulativeSampleCount == 0 ? 0.0 : (double)CumulativeValueSum / CumulativeSampleCount;


//#endif



//    private UInt128[] _chunks;
//    private int _count; // Gecachter Bitcount

//    public int Count
//    {
//        [MethodImpl(MethodImplOptions.AggressiveInlining)]
//        get => _count;
//    }

//    public bool IsEmpty
//    {
//        [MethodImpl(MethodImplOptions.AggressiveInlining)]
//        get => _count == 0;
//    }

//    public bool Any
//    {
//        [MethodImpl(MethodImplOptions.AggressiveInlining)]
//        get => _count > 0;
//    }

//    public BitSet()
//    {
//        _chunks = new UInt128[2]; // Initial: 256 Bits
//        _count = 0;
//    }

//    public BitSet(int initialCapacityBits)
//    {
//        if (initialCapacityBits < 0)
//            throw new ArgumentOutOfRangeException(nameof(initialCapacityBits), "Capacity must be non-negative.");

//        // Ersetzt die langsame Division durch einen ultraschnellen Bit-Shift (>> 7 entspricht / 128)
//        int chunkCount = (initialCapacityBits + 127) >> 7;

//        // Mindestens 2 Chunks (256 Bits) beibehalten
//        chunkCount = Math.Max(chunkCount, 2);

//        _chunks = new UInt128[chunkCount];
//        _count = 0; // Explizite Zuweisung (technisch Standard, aber gut für die Lesbarkeit)
//    }

//    private BitSet(UInt128[] chunks, int count)
//    {
//        _chunks = chunks;
//        _count = count;
//    }

//    /// <summary>
//    /// Sichert, dass genug Platz für den angegebenen Bit-Index vorhanden ist.
//    /// </summary>
//    private void EnsureCapacity(int bitIndex)
//    {
//        // Optimiert: Division durch Bit-Shift ersetzen
//        int requiredChunks = (bitIndex >> 7) + 1;

//        if (requiredChunks > _chunks.Length)
//        {
//            // Berechnet direkt die nächste benötigte Zweierpotenz ohne while-Schleife.
//            // BitOperations.RoundUpToPowerOf2 arbeitet extrem schnell auf CPU-Ebene.
//            int newCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)requiredChunks);

//            // Verhindert, dass die Kapazität kleiner wird als die Verdopplung des aktuellen Arrays
//            int doubleCurrent = _chunks.Length << 1; // entspricht _chunks.Length * 2
//            if (newCapacity < doubleCurrent)
//            {
//                newCapacity = doubleCurrent;
//            }

//            Array.Resize(ref _chunks, newCapacity);
//        }
//    }

//    /// <summary>
//    /// Gibt die Anzahl der Chunks zurück, die tatsächlich verwendet werden.
//    /// </summary>
//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    private int GetUsedChunks()
//    {
//        for (int i = _chunks.Length - 1; i >= 0; i--)
//        {
//            if (_chunks[i] != UInt128.Zero)
//                return i + 1;
//        }
//        return 0;
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public void Clear()
//    {
//        Array.Clear(_chunks);
//        _count = 0;
//    }

//    public bool Add(int bitIndex)
//    {
//        // Korrekter, schneller Range-Check für nicht-negative Zahlen
//        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

//        // Optimiert: Shift statt Division (/128) und Bitmaske statt Modulo (%128)
//        int chunkIndex = bitIndex >> 7;
//        int bitPosition = bitIndex & 127;

//        EnsureCapacity(bitIndex);

//        UInt128 bitMask = UInt128.One << bitPosition;
//        UInt128 oldValue = _chunks[chunkIndex];
//        UInt128 newValue = oldValue | bitMask;

//        if (oldValue != newValue)
//        {
//            _chunks[chunkIndex] = newValue;
//            _count++;
//            return true;
//        }

//        return false;
//    }

//    public bool Remove(int bitIndex)
//    {
//        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

//        int chunkIndex = bitIndex >> 7;
//        if (chunkIndex >= _chunks.Length)
//            return false;

//        int bitPosition = bitIndex & 127;
//        UInt128 bitMask = UInt128.One << bitPosition;
//        UInt128 oldValue = _chunks[chunkIndex];
//        UInt128 newValue = oldValue & ~bitMask;

//        if (oldValue != newValue)
//        {
//            _chunks[chunkIndex] = newValue;
//            _count--;
//            return true;
//        }

//        return false;
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public bool Contains(int bitIndex)
//    {
//        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);

//        int chunkIndex = bitIndex >> 7;
//        if (chunkIndex >= _chunks.Length)
//            return false;

//        // Blitzschneller Zugriff
//        return (_chunks[chunkIndex] & (UInt128.One << (bitIndex & 127))) != UInt128.Zero;
//    }

//    public bool Overlaps(BitSet other)
//    {
//        ArgumentNullException.ThrowIfNull(other);

//        int minChunks = Math.Min(_chunks.Length, other._chunks.Length);
//        for (int i = 0; i < minChunks; i++)
//        {
//            if ((_chunks[i] & other._chunks[i]) != UInt128.Zero)
//                return true;
//        }
//        return false;
//    }

//    /// <summary>
//    /// Vereinigung (OR) mit anderem BitSet (In-Place).
//    /// </summary>
//    public void UnionWith(BitSet other)
//    {
//        ArgumentNullException.ThrowIfNull(other);

//        int otherLength = other._chunks.Length;
//        if (otherLength == 0) return;

//        // Kapazität direkt über Bit-Shift absichern (maxChunks * 128)
//        int maxChunks = Math.Max(_chunks.Length, otherLength);
//        EnsureCapacity((maxChunks << 7) - 1);

//        // Spans holen, um Bounds-Checks in der Schleife komplett zu eliminieren
//        Span<UInt128> dest = _chunks;
//        ReadOnlySpan<UInt128> src = other._chunks;

//        // Nur bis zur Länge des anderen Arrays laufen, da danach nur UInt128.Zero verodert würde
//        for (int i = 0; i < src.Length; i++)
//        {
//            dest[i] |= src[i];
//        }

//        // Recount nutzt das optimierte PopCount-Muster
//        RecalculateCount();
//    }

//    /// <summary>
//    /// Erstellt eine neue Instanz mit der Vereinigung beider BitSets.
//    /// </summary>
//    public BitSet Union(BitSet other)
//    {
//        ArgumentNullException.ThrowIfNull(other);

//        int chunksA = _chunks.Length;
//        int chunksB = other._chunks.Length;
//        int maxChunks = Math.Max(chunksA, chunksB);

//        // Neues Set mit der Zielkapazität erstellen (maxChunks * 128)
//        var result = new BitSet(maxChunks << 7);

//        ReadOnlySpan<UInt128> spanA = _chunks;
//        ReadOnlySpan<UInt128> spanB = other._chunks;
//        Span<UInt128> dest = result._chunks;

//        // Schritt 1: Das längere der beiden Sets direkt in das Ziel-Array kopieren
//        if (chunksA >= chunksB)
//        {
//            spanA.CopyTo(dest);
//            // Schritt 2: Nur die Elemente von B verodern (da B kürzer oder gleich lang ist)
//            for (int i = 0; i < chunksB; i++)
//            {
//                dest[i] |= spanB[i];
//            }
//        }
//        else
//        {
//            spanB.CopyTo(dest);
//            // Schritt 2: Nur die Elemente von A verodern
//            for (int i = 0; i < chunksA; i++)
//            {
//                dest[i] |= spanA[i];
//            }
//        }

//        result.RecalculateCount();
//        return result;
//    }

//    /// <summary>
//    /// Erstellt eine neue Instanz mit der Schnittmenge.
//    /// </summary>
//    public BitSet Intersect(BitSet other)
//    {
//        ArgumentNullException.ThrowIfNull(other);

//        int minChunks = Math.Min(_chunks.Length, other._chunks.Length);
//        var result = new BitSet(minChunks << 7); // minChunks * 128

//        // Erzeuge Spans für direkten Speicherzugriff ohne Bounds-Checks
//        ReadOnlySpan<UInt128> sourceA = _chunks;
//        ReadOnlySpan<UInt128> sourceB = other._chunks;
//        Span<UInt128> dest = result._chunks;

//        for (int i = 0; i < minChunks; i++)
//        {
//            dest[i] = sourceA[i] & sourceB[i];
//        }

//        result.RecalculateCount();
//        return result;
//    }

//    /// <summary>
//    /// Neuberechnet den Count durch Zählen aller gesetzten Bits.
//    /// </summary>
//    private void RecalculateCount()
//    {
//        _count = 0;
//        foreach (var chunk in _chunks)
//        {
//            _count += (int)UInt128.PopCount(chunk);
//        }
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public bool TryGetFirst(out int first)
//    {
//        // Span eliminiert sämtliche Bounds-Checks in der Schleife
//        ReadOnlySpan<UInt128> chunks = _chunks;

//        for (int i = 0; i < chunks.Length; i++)
//        {
//            UInt128 chunk = chunks[i];
//            if (chunk != UInt128.Zero)
//            {
//                int tzc = (int)UInt128.TrailingZeroCount(chunk);
//                first = (i << 7) + tzc;
//                return true;
//            }
//        }

//        first = -1;
//        return false;
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public bool TryGetLast(out int last)
//    {
//        ReadOnlySpan<UInt128> chunks = _chunks;

//        // Von hinten nach vorne durchsuchen
//        for (int i = chunks.Length - 1; i >= 0; i--)
//        {
//            UInt128 chunk = chunks[i];
//            if (chunk != UInt128.Zero)
//            {
//                // Führende Nullen des 128-Bit-Blocks zählen
//                int lzc = (int)UInt128.LeadingZeroCount(chunk);

//                // Höchstes gesetztes Bit im aktuellen Chunk berechnen
//                // (127 ist das am weitesten links stehende Bit in einem UInt128)
//                int highestBitInChunk = 127 - lzc;

//                // i << 7 entspricht i * 128
//                last = (i << 7) + highestBitInChunk;
//                return true;
//            }
//        }

//        last = -1;
//        return false;
//    }

//    public int CopyTo(Span<int> destination)
//    {
//        if (destination.Length < _count)
//            throw new ArgumentException("Destination span is too short.", nameof(destination));

//        int index = 0;
//        ReadOnlySpan<UInt128> chunks = _chunks;

//        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
//        {
//            UInt128 chunk = chunks[chunkIndex];
//            int baseBitIndex = chunkIndex << 7; // Ersetzt chunkIndex * 128

//            while (chunk != UInt128.Zero)
//            {
//                int tzc = (int)UInt128.TrailingZeroCount(chunk);
//                destination[index++] = baseBitIndex + tzc;
//                chunk &= chunk - UInt128.One; // BLSR
//            }
//        }

//        return _count;
//    }

//    public int[] ToArray()
//    {
//        if (_count == 0)
//            return [];

//        int[] array = new int[_count];
//        CopyTo(array);
//        return array;
//    }

//    public BitSet128Enumerator GetEnumerator() => new(this);

//    public ref struct BitSet128Enumerator
//    {
//        private readonly UInt128[] _chunks;
//        private int _chunkIndex;
//        private UInt128 _currentChunk;
//        private int _current;

//        internal BitSet128Enumerator(BitSet set)
//        {
//            _chunks = set._chunks; // Lokaler Cache des Arrays
//            _chunkIndex = 0;
//            _current = -1;
//            _currentChunk = _chunks.Length > 0 ? _chunks[0] : UInt128.Zero;
//        }

//        [MethodImpl(MethodImplOptions.AggressiveInlining)]
//        public bool MoveNext()
//        {
//            while (_currentChunk == UInt128.Zero)
//            {
//                _chunkIndex++;
//                if (_chunkIndex >= _chunks.Length)
//                    return false;

//                _currentChunk = _chunks[_chunkIndex];
//            }

//            // Nutzt TZO und BLSR
//            int tzc = (int)UInt128.TrailingZeroCount(_currentChunk);
//            _current = (_chunkIndex << 7) + tzc; // i * 128 wird zu i << 7
//            _currentChunk &= _currentChunk - UInt128.One;
//            return true;
//        }

//        public readonly int Current => _current;
//    }

//    public BitSet128UnsetEnumerator EnumerateUnset(int limit)
//    {
//        if (limit < 0)
//            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be non-negative.");
//        return new BitSet128UnsetEnumerator(this, limit);
//    }

//    public ref struct BitSet128UnsetEnumerator
//    {
//        private readonly UInt128[] _chunks;
//        private readonly int _limit;
//        private int _current;
//        private int _chunkIndex;
//        private UInt128 _currentChunk;

//        internal BitSet128UnsetEnumerator(BitSet set, int limit)
//        {
//            _chunks = set._chunks;
//            _limit = limit;
//            _current = -1;
//            _chunkIndex = 0;

//            if (_chunks.Length > 0)
//            {
//                _currentChunk = ~_chunks[0];
//                int chunkBits = Math.Min(128, limit);
//                if (chunkBits < 128)
//                {
//                    _currentChunk &= (UInt128.One << chunkBits) - UInt128.One;
//                }
//            }
//            else
//            {
//                InitVirtualChunk();
//            }
//        }

//        [MethodImpl(MethodImplOptions.AggressiveInlining)]
//        private void InitVirtualChunk()
//        {
//            int baseBitIndex = _chunkIndex << 7;
//            int remainingBits = _limit - baseBitIndex;
//            if (remainingBits > 0)
//            {
//                _currentChunk = (UInt128.One << Math.Min(remainingBits, 128)) - UInt128.One;
//            }
//            else
//            {
//                _currentChunk = UInt128.Zero;
//            }
//        }

//        [MethodImpl(MethodImplOptions.AggressiveInlining)]
//        public bool MoveNext()
//        {
//            while (true)
//            {
//                if (_currentChunk != UInt128.Zero)
//                {
//                    int tzc = (int)UInt128.TrailingZeroCount(_currentChunk);
//                    int bitIndex = (_chunkIndex << 7) + tzc; // Multiplikation zu Shift optimiert

//                    if (bitIndex >= _limit)
//                        return false;

//                    _current = bitIndex;
//                    _currentChunk &= _currentChunk - UInt128.One; // BLSR
//                    return true;
//                }

//                _chunkIndex++;
//                int nextBaseBitIndex = _chunkIndex << 7;
//                if (nextBaseBitIndex >= _limit)
//                    return false;

//                if (_chunkIndex < _chunks.Length)
//                {
//                    _currentChunk = ~_chunks[_chunkIndex];

//                    int remainingBits = _limit - nextBaseBitIndex;
//                    if (remainingBits < 128)
//                    {
//                        _currentChunk &= (UInt128.One << remainingBits) - UInt128.One;
//                    }
//                }
//                else
//                {
//                    // Wichtig: Direkt den virtuellen Chunk initialisieren
//                    // Falls dieser abgearbeitet ist, bricht die Schleife beim nächsten Durchlauf ab
//                    InitVirtualChunk();
//                    if (_currentChunk == UInt128.Zero)
//                        return false;
//                }
//            }
//        }

//        public readonly int Current => _current;
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public bool Equals(BitSet? other)
//    {
//        if (other is null) return false;
//        if (ReferenceEquals(this, other)) return true;
//        if (_count != other._count) return false;

//        // Phasen-Vergleich: Garantiert SIMD-Vektorisierung durch den JIT-Compiler (.NET 10)
//        ReadOnlySpan<UInt128> spanThis = _chunks;
//        ReadOnlySpan<UInt128> spanOther = other._chunks;

//        int minLength = Math.Min(spanThis.Length, spanOther.Length);

//        // Blitzschneller nativer Speichervergleich für den gemeinsamen Teil
//        if (!spanThis[..minLength].SequenceEqual(spanOther[..minLength]))
//            return false;

//        // Überhang validieren (muss komplett Zero sein)
//        if (spanThis.Length > minLength)
//        {
//            foreach (var chunk in spanThis[minLength..])
//            {
//                if (chunk != UInt128.Zero) return false;
//            }
//        }
//        else if (spanOther.Length > minLength)
//        {
//            foreach (var chunk in spanOther[minLength..])
//            {
//                if (chunk != UInt128.Zero) return false;
//            }
//        }

//        return true;
//    }
//    public override bool Equals(object? obj) => Equals(obj as BitSet);

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public override int GetHashCode()
//    {
//        var hash = new HashCode();
//        int usedChunks = GetUsedChunks();

//        // Lokale Referenz für optimierte CPU-Pipeline
//        ReadOnlySpan<UInt128> chunks = _chunks;
//        for (int i = 0; i < usedChunks; i++)
//        {
//            hash.Add(chunks[i]);
//        }
//        hash.Add(_count);
//        return hash.ToHashCode();
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public static bool operator ==(BitSet? left, BitSet? right)
//    {
//        return ReferenceEquals(left, right) || (left is not null && right is not null && left.Equals(right));
//    }

//    [MethodImpl(MethodImplOptions.AggressiveInlining)]
//    public static bool operator !=(BitSet? left, BitSet? right) => !(left == right);

//    public override string ToString()
//    {
//        if (_count == 0)
//            return "{}";

//        // Kapazität grob vorab schätzen, um Reallokationen des StringBuilders zu verhindern.
//        // Pro gesetztem Bit rechnen wir im Schnitt mit ~5 Zeichen (Zahl + Komma + Leerzeichen) + Klammern.
//        int estimatedCapacity = (_count * 5) + 4;
//        var sb = new System.Text.StringBuilder(estimatedCapacity);
//        sb.Append("{ ");

//        ReadOnlySpan<UInt128> chunks = _chunks;
//        bool isFirst = true;

//        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
//        {
//            UInt128 chunk = chunks[chunkIndex];
//            if (chunk == UInt128.Zero) continue;

//            int baseBitIndex = chunkIndex << 7; // entspricht chunkIndex * 128

//            while (chunk != UInt128.Zero)
//            {
//                int tzc = (int)UInt128.TrailingZeroCount(chunk);
//                int bitIndex = baseBitIndex + tzc;

//                if (!isFirst)
//                {
//                    sb.Append(", ");
//                }
//                else
//                {
//                    isFirst = false;
//                }

//                // ISpanFormattable wird in .NET automatisch genutzt, um Int32 allokationsfrei anzuhängen
//                sb.Append(bitIndex);

//                chunk &= chunk - UInt128.One; // BLSR: Löscht das niedrigste gesetzte Bit
//            }
//        }

//        sb.Append(" }");
//        return sb.ToString();
//    }
//}

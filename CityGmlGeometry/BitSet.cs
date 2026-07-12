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
    public ulong[] Chunks;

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
        Chunks = new ulong[4];
        _count = 0;
    }
    public BitSet(ReadOnlySpan<ulong> chunks, int count)
    {
        // Initial: 4 Chunks à 64 Bits = 256 Bits (entspricht exakt deinen 2 UInt128 Chunks)
        Chunks = chunks.ToArray();
        _count = count;
    }

    public BitSet(int initialCapacityBits)
    {
        if (initialCapacityBits < 0)
            throw new ArgumentOutOfRangeException(nameof(initialCapacityBits), "Capacity must be non-negative.");

        // Ersetzt die Division durch 64 mit einem ultraschnellen Bit-Shift (>> 6)
        int chunkCount = (initialCapacityBits + 63) >> 6;

        // Mindestens 4 Chunks beibehalten, um die 256 Bits deiner vorherigen Basis zu garantieren
        chunkCount = Math.Max(chunkCount, 4);

        Chunks = new ulong[chunkCount];
        _count = 0;
    }

    // --- Hocheffiziente Kernmethoden für den Kanten-Algorithmus ---

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool IsSet(int index)
    {
        // Da das Array dynamisch wachsen kann, sichern wir es ab 
        // (oder du vergrößerst es im Set-Schritt automatisch)
        int chunkIdx = index >> 6;
        return index >= 0 && chunkIdx < Chunks.Length && (Chunks[chunkIdx] & (1UL << (index & 63))) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Set(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        int chunkIdx = index >> 6;

        // Dynamisches Wachstum (falls nötig), analog zu deiner alten Logik
        if (chunkIdx >= Chunks.Length) EnsureCapacity(index + 1);

        ulong mask = 1UL << (index & 63);
        ulong current = Chunks[chunkIdx];

        // Nur wenn das Bit noch nicht gesetzt war, erhöhen wir den cached Count
        // Das geschieht komplett branchless (ohne if)!
        _count += (int)(((~current & mask) >> (index & 63)) & 1UL);

        Chunks[chunkIdx] = current | mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Unset(int index)
    {
        int chunkIdx = index >> 6;
        if (index < 0 || chunkIdx >= Chunks.Length) return;

        ulong mask = 1UL << (index & 63);
        ulong current = Chunks[chunkIdx];

        // Reduziere den Count branchless, falls das Bit gesetzt war
        _count -= (int)(((current & mask) >> (index & 63)) & 1UL);

        Chunks[chunkIdx] = current & ~mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void EnsureCapacity(int bitIndex)
    {
        // Anpassung: Division durch 64 via Bit-Shift (>> 6 statt >> 7)
        int requiredChunks = (bitIndex >> 6) + 1;

        if (requiredChunks > Chunks.Length)
        {
            // Deine geniale RoundUp-Logik bleibt voll erhalten!
            int newCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)requiredChunks);

            // Verdopplungs-Schutz via Bit-Shift (<< 1 entspricht * 2)
            int doubleCurrent = Chunks.Length << 1;
            if (newCapacity < doubleCurrent)
            {
                newCapacity = doubleCurrent;
            }

            // Array hocheffizient vergrößern
            Array.Resize(ref Chunks, newCapacity);
        }
    }

    public BitSet Clone()
    {
        var chunks = new ulong[Chunks.Length];
        Chunks.AsSpan().CopyTo(chunks);
        return new(chunks, _count);
    }

    private BitSet(ulong[] chunks, int count)
    {
        Chunks = chunks;
        _count = count;
    }

    /// <summary>
    /// Gibt die Anzahl der Chunks zurück, die tatsächlich verwendet werden.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetUsedChunks()
    {
        for (int i = Chunks.Length - 1; i >= 0; i--)
        {
            if (Chunks[i] != 0UL)
                return i + 1;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void RecalculateCount()
    {
        int count = 0;
        ReadOnlySpan<ulong> chunks = Chunks;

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
        Array.Clear(Chunks);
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
        ulong oldValue = Chunks[chunkIndex];
        ulong newValue = oldValue | bitMask;

        // Wenn sich der Wert geändert hat, war das Bit vorher 0
        if (oldValue != newValue)
        {
            Chunks[chunkIndex] = newValue;
            _count++;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Remove(int bitIndex)
    {
        int chunkIndex = bitIndex >> 6;
        if (bitIndex < 0 || chunkIndex >= Chunks.Length)
            return false;

        int bitPosition = bitIndex & 63;
        ulong bitMask = 1UL << bitPosition;
        ulong oldValue = Chunks[chunkIndex];
        ulong newValue = oldValue & ~bitMask;

        // Wenn sich der Wert geändert hat, war das Bit vorher 1
        if (oldValue != newValue)
        {
            Chunks[chunkIndex] = newValue;
            _count--;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Contains(int bitIndex)
    {
        int chunkIndex = bitIndex >> 6;
        if (bitIndex < 0 || chunkIndex >= Chunks.Length)
            return false;

        // Extrem schneller, registerbasierter Bit-Test
        return (Chunks[chunkIndex] & (1UL << (bitIndex & 63))) != 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Overlaps(BitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        // Ein Overlap kann logischerweise nur in der Schnittmenge der Array-Längen stattfinden
        int minChunks = Math.Min(Chunks.Length, other.Chunks.Length);

        for (int i = 0; i < minChunks; i++)
        {
            if ((Chunks[i] & other.Chunks[i]) != 0UL)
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

        int otherLength = other.Chunks.Length;
        if (otherLength == 0) return;

        int maxChunks = Math.Max(Chunks.Length, otherLength);

        // Anpassung: Kapazität über 64er Bit-Shift absichern (maxChunks * 64)
        EnsureCapacity((maxChunks << 6) - 1);

        // Spans holen eliminiert Bounds-Checks in der Schleife
        Span<ulong> dest = Chunks;
        ReadOnlySpan<ulong> src = other.Chunks;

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

        int chunksA = Chunks.Length;
        int chunksB = other.Chunks.Length;
        int maxChunks = Math.Max(chunksA, chunksB);

        // Anpassung: Neues Set mit Zielkapazität erstellen (maxChunks * 64)
        var result = new BitSet(maxChunks << 6);

        ReadOnlySpan<ulong> spanA = Chunks;
        ReadOnlySpan<ulong> spanB = other.Chunks;
        Span<ulong> dest = result.Chunks;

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

        int minChunks = Math.Min(Chunks.Length, other.Chunks.Length);

        // Anpassung: minChunks * 64 via Shift (<< 6)
        var result = new BitSet(minChunks << 6);

        ReadOnlySpan<ulong> sourceA = Chunks;
        ReadOnlySpan<ulong> sourceB = other.Chunks;
        Span<ulong> dest = result.Chunks;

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
        ReadOnlySpan<ulong> chunks = Chunks;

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
        Span<ulong> chunks = Chunks;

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
        ReadOnlySpan<ulong> chunks = Chunks;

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
        Span<ulong> chunks = Chunks;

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
        ReadOnlySpan<ulong> chunks = Chunks;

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
            _chunks = set.Chunks; // Lokaler Cache des internen Arrays für schnellen Zugriff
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
            _chunks = set.Chunks;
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

        ReadOnlySpan<ulong> spanThis = Chunks;
        ReadOnlySpan<ulong> spanOther = other.Chunks;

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
        ReadOnlySpan<ulong> chunks = Chunks;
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

        ReadOnlySpan<ulong> chunks = Chunks;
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

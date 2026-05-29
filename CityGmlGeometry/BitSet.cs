using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace CityGmlGeometry;

public struct BitSet64
{
    private ulong _bits; // Belegt exakt 8 Byte (statt 64 Byte bei Vector512)

    // Konstruktor für interne Vektor-Zuweisungen
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BitSet64(ulong bits) => _bits = bits;

    /// <summary>
    /// Prüft in einem einzigen CPU-Takt, ob das Set komplett leer ist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsEmpty()
    {
        // Der JIT-Compiler übersetzt diesen Vergleich direkt in einen hocheffizienten 
        // Vektor-Test-Befehl (z. B. vptest / vtestps auf Hardware-Ebene).
        return _bits == 0UL;
    }

    /// <summary>
    /// Prüft blitzschnell, ob mindestens ein Element im Set enthalten ist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Any()
    {
        // Das exakte logische Gegenteil von IsEmpty. 
        // Erzeugt ebenfalls nur einen einzigen, extrem schnellen CPU-Befehl.
        return _bits != 0UL;
    }

    // Setzt alle 512 Bits im bestehenden Struct in einem einzigen CPU-Takt auf Null zurück.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe void Clear()
    {
        _bits = 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(int value)
    {
        ulong mask = 1UL << value;
        if ((_bits & mask) != 0UL) return false;
        _bits |= mask;
        return true;
    }

    /// <summary>
    /// Entfernt eine Zahl aus dem Set. Gibt true zurück, wenn sie vorhanden war.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(int value)
    {
        // Die Überprüfung via (uint) fängt negative Zahlen und Zahlen >= 64 gleichzeitig ab
        if ((uint)value >= 64) throw new ArgumentOutOfRangeException(nameof(value));

        ulong bitMask = 1UL << value;

        if ((_bits & bitMask) == 0UL) return false; // Nicht vorhanden

        _bits &= ~bitMask; // Bit löschen
        return true;
    }

    /// <summary>
    /// Prüft blitzschnell, ob eine Zahl im Set enthalten ist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(int value)
    {
        return (uint)value >= 64 
            ? throw new ArgumentOutOfRangeException(nameof(value)) 
            : (_bits & (1UL << value)) != 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int Count() => BitOperations.PopCount(_bits);

    /// <summary>
    /// Prüft, ob sich zwei Sets überschneiden (mindestens ein gemeinsames Element).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(BitSet64 other)
    {
        return (_bits & other._bits) != 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet64 operator &(BitSet64 left, BitSet64 right)
    => new(left._bits & right._bits); // Wird zu 'vpandq' in AVX-512

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet64 operator |(BitSet64 left, BitSet64 right)
        => new(left._bits | right._bits); // Wird zu 'vporq' in AVX-512

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet64 operator ^(in BitSet64 left, in BitSet64 right)
        => new(left._bits ^ right._bits); // Wird zu 'vpxorq' in AVX-512

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet64 operator ~(in BitSet64 set)
        => new(~set._bits); // Invertiert alle 64 Bits simultan

    /// <summary>
    /// Ermöglicht die Nutzung von foreach ohne jegliche Heap-Allokation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet64Enumerator GetEnumerator() => new(this);

    /// <summary>
    /// Ultraschneller Enumerator für das 64-Bit Set.
    /// </summary>
    public ref struct BitSet64Enumerator
    {
        private ulong _remainingBits;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet64Enumerator(BitSet64 set)
        {
            // Wir kopieren das ulong einfach in den Enumerator
            _remainingBits = set._bits;
            _current = -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_remainingBits == 0) return false;

            // TZCNT: Findet sofort die Position der nächsten 1 von rechts
            int trailingZeros = BitOperations.TrailingZeroCount(_remainingBits);
            _current = trailingZeros;

            // Löscht das gefundene Bit in einem einzigen CPU-Takt
            _remainingBits &= _remainingBits - 1;
            return true;
        }

        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }

    /// <summary>
    /// Gibt einen Enumerator zurück, der alle NICHT gesetzten Indizes bis zu einem Limit durchläuft.
    /// </summary>
    /// <param name="limit">Die exklusive Obergrenze für die Indizes (0 bis maximal 64).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet64UnsetEnumerator EnumerateUnset(int limit)
    {
        if ((uint)limit > 64) throw new ArgumentOutOfRangeException(nameof(limit));
        return new BitSet64UnsetEnumerator(this, limit);
    }

    /// <summary>
    /// Ultraschneller Unset-Enumerator für das 64-Bit Set.
    /// </summary>
    public ref struct BitSet64UnsetEnumerator
    {
        private readonly int _limit;
        private ulong _remainingBits;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet64UnsetEnumerator(BitSet64 set, int limit)
        {
            _limit = limit;
            _current = -1;

            // Invertiert das ulong: Alle 0-Bits werden zu 1-Bits
            _remainingBits = ~set._bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_remainingBits == 0) return false;

            // Findet die nächste 1 (was im Original eine 0 war)
            int trailingZeros = BitOperations.TrailingZeroCount(_remainingBits);
            _current = trailingZeros;

            // Wenn das gewünschte Limit erreicht oder überschritten ist, brechen wir sofort ab
            if (_current >= _limit) return false;

            // Löscht das gefundene Bit
            _remainingBits &= _remainingBits - 1;
            return true;
        }

        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }

}


public struct BitSet512
{
    // Hält exakt 512 Bits (8 * 64-Bit ulong) direkt auf dem Stack
    private Vector512<ulong> _bits;

    // Konstruktor für interne Vektor-Zuweisungen
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BitSet512(Vector512<ulong> bits) => _bits = bits;

    /// <summary>
    /// Prüft in einem einzigen CPU-Takt, ob das Set komplett leer ist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsEmpty()
    {
        // Der JIT-Compiler übersetzt diesen Vergleich direkt in einen hocheffizienten 
        // Vektor-Test-Befehl (z. B. vptest / vtestps auf Hardware-Ebene).
        return _bits == Vector512<ulong>.Zero;
    }

    /// <summary>
    /// Prüft blitzschnell, ob mindestens ein Element im Set enthalten ist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Any()
    {
        // Das exakte logische Gegenteil von IsEmpty. 
        // Erzeugt ebenfalls nur einen einzigen, extrem schnellen CPU-Befehl.
        return _bits != Vector512<ulong>.Zero;
    }

    // Setzt alle 512 Bits im bestehenden Struct in einem einzigen CPU-Takt auf Null zurück.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe void Clear()
    {
        _bits = Vector512<ulong>.Zero;
    }
    /// <summary>
    /// Fügt eine Zahl (0-511) zum Set hinzu. Gibt true zurück, wenn sie neu war.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe bool Add(int value)
    {
        if ((uint)value >= 512) throw new ArgumentOutOfRangeException(nameof(value));

        int wordIdx = value >> 6;            // value / 64
        ulong bitMask = 1UL << (value & 63);  // value % 64

        // Holt die direkte Speicheradresse des Vektors als ulong-Pointer
        ulong* pBits = (ulong*)Unsafe.AsPointer(ref _bits);
        ulong current = pBits[wordIdx];

        if ((current & bitMask) != 0) return false;

        pBits[wordIdx] = current | bitMask;
        return true;
    }

    /// <summary>
    /// Entfernt eine Zahl aus dem Set. Gibt true zurück, wenn sie vorhanden war.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe bool Remove(int value)
    {
        if ((uint)value >= 512) throw new ArgumentOutOfRangeException(nameof(value));

        int wordIdx = value >> 6;
        ulong bitMask = 1UL << (value & 63);

        ulong* pBits = (ulong*)Unsafe.AsPointer(ref _bits);
        ulong current = pBits[wordIdx];

        if ((current & bitMask) == 0) return false;

        pBits[wordIdx] = current & ~bitMask;
        return true;
    }

    /// <summary>
    /// Prüft blitzschnell, ob eine Zahl im Set enthalten ist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(int value)
    {
        if ((uint)value >= 512) throw new ArgumentOutOfRangeException(nameof(value));

        // Da die Methode readonly ist, kopieren wir nichts, sondern nutzen die JIT-Intrinsic
        return (_bits.GetElement(value >> 6) & (1UL << (value & 63))) != 0;
    }

    /// <summary>
    /// Zählt alle gesetzten Bits im Set via ultraschnellem Hardware-Scalar-PopCount.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly unsafe int Count()
    {
        // Direktes Abgreifen der 8 ulongs im Stack
        fixed (Vector512<ulong>* pVector = &_bits)
        {
            ulong* pBits = (ulong*)pVector;

            // Der JIT-Compiler entrollt diese feste Schleife komplett (Loop Unrolling).
            // Das resultiert in 8 aufeinanderfolgenden, nativen CPU-'popcnt'-Befehlen.
            int count = BitOperations.PopCount(pBits[0]);
            count += BitOperations.PopCount(pBits[1]);
            count += BitOperations.PopCount(pBits[2]);
            count += BitOperations.PopCount(pBits[3]);
            count += BitOperations.PopCount(pBits[4]);
            count += BitOperations.PopCount(pBits[5]);
            count += BitOperations.PopCount(pBits[6]);
            count += BitOperations.PopCount(pBits[7]);

            return count;
        }
    }

    /// <summary>
    /// Prüft, ob sich zwei Sets überschneiden (mindestens ein gemeinsames Element).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(in BitSet512 other)
    {
        return (_bits & other._bits) != Vector512<ulong>.Zero;
    }

    // --- High-Performance SIMD Bit-Operationen ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet512 operator &(in BitSet512 left, in BitSet512 right)
        => new(left._bits & right._bits); // Wird zu 'vpandq' in AVX-512

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet512 operator |(in BitSet512 left, in BitSet512 right)
        => new(left._bits | right._bits); // Wird zu 'vporq' in AVX-512

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet512 operator ^(in BitSet512 left, in BitSet512 right)
        => new(left._bits ^ right._bits); // Wird zu 'vpxorq' in AVX-512

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet512 operator ~(in BitSet512 set)
        => new(~set._bits); // Invertiert alle 512 Bits simultan

    /// <summary>
    /// Ermöglicht die Nutzung von foreach ohne jegliche Heap-Allokation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet512Enumerator GetEnumerator() => new(this);

    /// <summary>
    /// Der eigentliche Enumerator als ultraschnelles ref struct.
    /// </summary>
    public ref struct BitSet512Enumerator
    {
        private readonly BitSet512 _set;
        private int _wordIndex;
        private ulong _currentWord;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet512Enumerator(BitSet512 set)
        {
            _set = set;
            _wordIndex = 0;
            _current = -1;

            // Initialisiere das erste ulong-Wort direkt aus dem Vektor
            _currentWord = set._bits.GetElement(0);
        }

        /// <summary>
        /// Sucht blitzschnell das nächste gesetzte Bit.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            // Schleife über die 8 ulong-Blöcke (wird vom JIT extrem optimiert)
            while (_currentWord == 0)
            {
                _wordIndex++;
                if (_wordIndex >= 8) return false; // Am Ende des Sets angekommen

                _currentWord = _set._bits.GetElement(_wordIndex);
            }

            // Hardware-Befehl (TZCNT): Zählt die Nullen von rechts bis zum ersten gesetzten Bit
            int trailingZeros = BitOperations.TrailingZeroCount(_currentWord);

            // Berechne den echten int-Wert im Set (Block-Index * 64 + Bit-Position)
            _current = (_wordIndex << 6) + trailingZeros;

            // Löscht das gerade gefundene Bit aus dem temporären Wort, 
            // damit beim nächsten Aufruf das darauffolgende Bit gefunden wird.
            _currentWord &= _currentWord - 1;

            return true;
        }

        /// <summary>
        /// Gibt den aktuellen int-Wert zurück.
        /// </summary>
        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }

    /// <summary>
    /// Gibt einen Enumerator zurück, der alle NICHT gesetzten Indizes bis zu einem Limit durchläuft.
    /// </summary>
    /// <param name="limit">Die exklusive Obergrenze für die Indizes (0 bis maximal 512).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet512UnsetEnumerator EnumerateUnset(int limit)
    {
        if ((uint)limit > 512) throw new ArgumentOutOfRangeException(nameof(limit));
        return new BitSet512UnsetEnumerator(this, limit);
    }

    /// <summary>
    /// Der hocheffiziente Unset-Enumerator als ref struct.
    /// </summary>
    public ref struct BitSet512UnsetEnumerator
    {
        private readonly BitSet512 _set;
        private readonly int _limit;
        private int _wordIndex;
        private ulong _currentWord;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet512UnsetEnumerator(BitSet512 set, int limit)
        {
            _set = set;
            _limit = limit;
            _wordIndex = 0;
            _current = -1;

            // Trick: Wir invertieren das Wort direkt mit '~'. 
            // Alle ungesetzten Bits werden zu 1, gesetzte Bits zu 0.
            _currentWord = ~set._bits.GetElement(0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            // Schleife über die ulong-Blöcke
            while (_currentWord == 0)
            {
                _wordIndex++;
                if (_wordIndex >= 8) return false;

                // Auch hier: Invertiert einlesen
                _currentWord = ~_set._bits.GetElement(_wordIndex);
            }

            // Findet die nächste 1 (was im Original-Set eine 0 war)
            int trailingZeros = BitOperations.TrailingZeroCount(_currentWord);

            // Berechne den Index
            _current = (_wordIndex << 6) + trailingZeros;

            // Wenn das Limit erreicht oder überschritten ist, brechen wir sofort ab
            if (_current >= _limit) return false;

            // Löscht das gefundene Bit aus dem temporären Wort
            _currentWord &= _currentWord - 1;

            return true;
        }

        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }
}
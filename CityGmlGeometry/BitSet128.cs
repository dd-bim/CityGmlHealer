using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

public struct BitSet128
{
    // Belegt exakt 16 Byte im Speicher (2x 64-Bit CPU-Wörter)
    private UInt128 _bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BitSet128(UInt128 bits) => _bits = bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsEmpty() => _bits == UInt128.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Any() => _bits != UInt128.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear() => _bits = UInt128.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(int value)
    {
        // Korrektur 1: Richtige Bereichsprüfung für 128 Bits
        if ((uint)value >= 128) throw new ArgumentOutOfRangeException(nameof(value));

        // Korrektur 2: Maske MUSS UInt128 sein, um Shifts > 63 zu erlauben
        UInt128 bitMask = UInt128.One << value;
        if ((_bits & bitMask) != UInt128.Zero) return false;

        _bits |= bitMask;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(int value)
    {
        // Korrektur 1: Grenze auf 128 angehoben
        if ((uint)value >= 128) throw new ArgumentOutOfRangeException(nameof(value));

        // Korrektur 2: Maske auf UInt128 korrigiert
        UInt128 bitMask = UInt128.One << value;
        if ((_bits & bitMask) == UInt128.Zero) return false;

        _bits &= ~bitMask;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(int value)
    {
        // Korrektur 1 & 2: Grenze angehoben und Maske als UInt128 ausgeführt
        return (uint)value >= 128
            ? throw new ArgumentOutOfRangeException(nameof(value))
            : (_bits & (UInt128.One << value)) != UInt128.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int Count() => (int)UInt128.PopCount(_bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(in BitSet128 other) => (_bits & other._bits) != UInt128.Zero;

    // --- Mathematische Mengenoperatoren (Optimiert mit 'in' für 16 Byte structs) ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator &(in BitSet128 left, in BitSet128 right) => new(left._bits & right._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator |(in BitSet128 left, in BitSet128 right) => new(left._bits | right._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator ^(in BitSet128 left, in BitSet128 right) => new(left._bits ^ right._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator ~(in BitSet128 set) => new(~set._bits);

    // --- Enumeratoren ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128Enumerator GetEnumerator() => new(this);

    public ref struct BitSet128Enumerator
    {
        private UInt128 _remainingBits;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet128Enumerator(BitSet128 set)
        {
            _remainingBits = set._bits;
            _current = -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_remainingBits == UInt128.Zero) return false;

            _current = (int)UInt128.TrailingZeroCount(_remainingBits);
            _remainingBits &= _remainingBits - 1; // Löscht das LSB hocheffizient
            return true;
        }

        public readonly int Current => _current;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128UnsetEnumerator EnumerateUnset(int limit)
    {
        return (uint)limit > 128 ? throw new ArgumentOutOfRangeException(nameof(limit)) : new BitSet128UnsetEnumerator(this, limit);
    }

    public ref struct BitSet128UnsetEnumerator
    {
        private readonly int _limit;
        private UInt128 _remainingBits;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet128UnsetEnumerator(BitSet128 set, int limit)
        {
            _limit = limit;
            _current = -1;
            _remainingBits = ~set._bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_remainingBits == UInt128.Zero) return false;

            _current = (int)UInt128.TrailingZeroCount(_remainingBits);
            if (_current >= _limit) return false;

            _remainingBits &= _remainingBits - 1;
            return true;
        }

        public readonly int Current => _current;
    }
}

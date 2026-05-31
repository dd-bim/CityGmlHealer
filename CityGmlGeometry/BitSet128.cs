using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

public struct BitSet128 : IEquatable<BitSet128>
{
    // Belegt exakt 16 Byte im Speicher (2x 64-Bit CPU-Wörter)
    private UInt128 _bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BitSet128(UInt128 bits) => _bits = bits;

    public readonly bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _bits == UInt128.Zero;
        }
    }

    public readonly bool Any
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _bits != UInt128.Zero;
        }
    }

    public readonly int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return (int)UInt128.PopCount(_bits);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear() => _bits = UInt128.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetFirst(out int first)
    {
        first = (int)UInt128.TrailingZeroCount(_bits);
        return first < 128;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetLast(out int last)
    {
        int leadingZeros = (int)UInt128.LeadingZeroCount(_bits);
        last = 127 - leadingZeros;
        return leadingZeros < 128;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(int value)
    {
        // Falls Validierung zwingend nötig:
        if ((uint)value >= 128) throw new ArgumentOutOfRangeException(nameof(value));

        UInt128 oldBits = _bits;
        UInt128 bitMask = UInt128.One << value;
        _bits = oldBits | bitMask;

        // Gibt true zurück, wenn sich die Bits geändert haben (Bit war vorher 0)
        return _bits != oldBits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(int value)
    {
        if ((uint)value >= 128) throw new ArgumentOutOfRangeException(nameof(value));

        UInt128 oldBits = _bits;
        UInt128 bitMask = UInt128.One << value;
        _bits = oldBits & ~bitMask;

        // Gibt true zurück, wenn sich die Bits geändert haben (Bit war vorher 1)
        return _bits != oldBits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(int value)
    {
        // Ohne Range-Check (maximal schnell):
        return (_bits & (UInt128.One << value)) != UInt128.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(in BitSet128 other) => (_bits & other._bits) != UInt128.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsSubsetOf(in BitSet128 other)
    {
        return (_bits & ~other._bits) == UInt128.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsProperSubsetOf(in BitSet128 other)
    {
        return (_bits & ~other._bits) == UInt128.Zero && _bits != other._bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsSupersetOf(in BitSet128 other)
    {
        return (other._bits & ~_bits) == UInt128.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsProperSupersetOf(in BitSet128 other)
    {
        return (other._bits & ~_bits) == UInt128.Zero && _bits != other._bits;
    }

    // Vereinigungsmenge (UnionWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UnionWith(in BitSet128 other) => _bits |= other._bits;

    // Schnittmenge (IntersectWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IntersectWith(in BitSet128 other) => _bits &= other._bits;

    // Differenzmenge (ExceptWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ExceptWith(in BitSet128 other) => _bits &= ~other._bits;

    // Symmetrische Differenz (SymmetricExceptWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SymmetricExceptWith(in BitSet128 other) => _bits ^= other._bits;

    // Vereinigungsmenge (UnionWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128 Union(in BitSet128 other) => new(_bits | other._bits);

    // Schnittmenge (IntersectWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128 Intersect(in BitSet128 other) => new(_bits & other._bits);

    // Differenzmenge (ExceptWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128 Except(in BitSet128 other) => new(_bits & ~other._bits);

    // Symmetrische Differenz (SymmetricExceptWith)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128 SymmetricExcept(in BitSet128 other) => new(_bits ^ other._bits);

    // --- Mathematische Mengenoperatoren (Optimiert mit 'in' für 16 Byte structs) ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator &(in BitSet128 left, in BitSet128 right) => new(left._bits & right._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator |(in BitSet128 left, in BitSet128 right) => new(left._bits | right._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator ^(in BitSet128 left, in BitSet128 right) => new(left._bits ^ right._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSet128 operator ~(in BitSet128 set) => new(~set._bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int CopyTo(Span<int> destination)
    {
        // Sicherheitsprüfung: Reicht der Platz im Ziel-Span?
        int count = (int)UInt128.PopCount(_bits);
        if (destination.Length < count)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        UInt128 remaining = _bits;
        int index = 0;

        // Hochoptimierte Schleife ohne Verzweigungen
        while (remaining != UInt128.Zero)
        {
            destination[index++] = (int)UInt128.TrailingZeroCount(remaining);
            remaining &= remaining - 1; // BLSR: Löscht das niedrigste gesetzte Bit
        }

        return count; // Gibt die Anzahl geschriebener Elemente zurück
    }

    public readonly int[] ToArray()
    {
        int count = (int)UInt128.PopCount(_bits);
        if (count == 0) return []; // Cache-Ausnutzung von .NET

        int[] array = new int[count];
        UInt128 remaining = _bits;
        int index = 0;

        while (remaining != UInt128.Zero)
        {
            array[index++] = (int)UInt128.TrailingZeroCount(remaining);
            remaining &= remaining - 1;
        }

        return array;
    }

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
            _current = (int)UInt128.TrailingZeroCount(_remainingBits);

            // Wenn _current == 128, waren keine Bits mehr übrig
            if (_current >= 128) return false;

            _remainingBits &= _remainingBits - 1; // BLSR
            return true;
        }

        public readonly int Current => _current;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly BitSet128UnsetEnumerator EnumerateUnset(int limit)
    {
        // Erlaubt Werte von 0 bis 128
        return (uint)limit > 128 
            ? throw new ArgumentOutOfRangeException(nameof(limit)) 
            : new BitSet128UnsetEnumerator(this, limit);
    }

    public ref struct BitSet128UnsetEnumerator
    {
        private UInt128 _remainingBits;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSet128UnsetEnumerator(BitSet128 set, int limit)
        {
            _current = -1;

            // Invertieren
            UInt128 unsetBits = ~set._bits;

            // Maske erstellen, die nur Bits unterhalb des Limits behält
            // Wenn limit == 128, ist der Shift (UInt128.One << 128) wegen der 7-Bit-Maskierung 
            // mathematisch 1. Daher nutzen wir eine explizite Zuweisung für das Limit 128.
            UInt128 mask = limit == 128
                ? ~UInt128.Zero
                : (UInt128.One << limit) - UInt128.One;

            _remainingBits = unsetBits & mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            _current = (int)UInt128.TrailingZeroCount(_remainingBits);

            // Da wir oben maskiert haben, bedeutet >= 128 (bzw. == 128), 
            // dass keine relevanten ungesetzten Bits mehr existieren.
            if (_current >= 128) return false;

            _remainingBits &= _remainingBits - 1;
            return true;
        }

        public readonly int Current => _current;
    }

    // --- Gleichheitsprüfungen ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Equals(BitSet128 other) => _bits == other._bits;

    public override readonly bool Equals(object? obj) => obj is BitSet128 other && Equals(other);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override readonly int GetHashCode()
    {
        // UInt128.GetHashCode() ist in modernem .NET bereits perfekt optimiert 
        // und faltet die beiden 64-Bit-Hälften mittels XOR zusammen.
        return _bits.GetHashCode();
    }

    // --- Operatoren ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(in BitSet128 left, in BitSet128 right) => left._bits == right._bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(in BitSet128 left, in BitSet128 right) => left._bits != right._bits;

    public readonly string ToBinaryString()
    {
        // Erzeugt einen String mit exakt 128 Zeichen direkt im Speicher
        return string.Create(128, _bits, (span, bits) =>
        {
            // Wir teilen das UInt128 in das obere (MSB) und untere (LSB) ulong auf
            ulong upper = (ulong)(bits >> 64);
            ulong lower = (ulong)bits;

            // Oberes CPU-Wort (Bits 64-127) rückwärts befüllen
            for (int i = 63; i >= 0; i--)
            {
                span[i] = (char)('0' + (int)(upper & 1));
                upper >>= 1;
            }

            // Unteres CPU-Wort (Bits 0-63) rückwärts befüllen
            for (int i = 127; i >= 64; i--)
            {
                span[i] = (char)('0' + (int)(lower & 1));
                lower >>= 1;
            }
        });
    }

    public override readonly string ToString()
    {
        int count = (int)UInt128.PopCount(_bits);
        if (count == 0) return "{}";

        // 1. Länge exakt im Voraus berechnen, um Allokationen zu vermeiden
        int length = 2; // Für "{ " und " }"
        UInt128 remaining = _bits;
        while (remaining != UInt128.Zero)
        {
            int bit = (int)UInt128.TrailingZeroCount(remaining);
            // Bestimmt die Anzahl der Ziffern (1, 2 oder 3 Stellen für 0-127)
            length += bit < 10 ? 1 : (bit < 100 ? 2 : 3);
            remaining &= remaining - 1;
            if (remaining != UInt128.Zero) length += 2; // Für ", "
        }

        // 2. String direkt im Zielspeicher hocheffizient aufbauen
        return string.Create(length, _bits, (span, bits) =>
        {
            span[0] = '{';
            span[1] = ' ';
            int pos = 2;

            UInt128 rem = bits;
            while (rem != UInt128.Zero)
            {
                int bit = (int)UInt128.TrailingZeroCount(rem);

                // Nutzt ISpanFormattable der integrierten Typen für zero-allocation Formatierung
                bit.TryFormat(span[pos..], out int charsWritten);
                pos += charsWritten;

                rem &= rem - 1;
                if (rem != UInt128.Zero)
                {
                    span[pos++] = ',';
                    span[pos++] = ' ';
                }
            }
            span[pos] = ' ';
            span[pos + 1] = '}';
        });
    }

}

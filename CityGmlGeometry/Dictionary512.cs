using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace CityGmlGeometry;

public class Dictionary512<TValue> where TValue : class
{
    private BitSet512 _keys;
    private readonly TValue?[] _values = new TValue?[512];

    /// <summary>
    /// Schneller Indexer. Verursacht beim Lesen KEINEN BitSet-Overhead.
    /// </summary>
    public TValue this[int key]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // Direktes Auslesen aus dem Array – unschlagbar schnell.
            // Der JIT-Compiler optimiert den Bound-Check (0-511) perfekt.
            TValue? value = _values[key];
            if (value is null) throw new KeyNotFoundException($"Key {key} wurde nicht gefunden.");
            return value;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _keys.Add(key);       // Setzt das SIMD-Bit auf 1
            _values[key] = value; // Speichert die Referenz
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(int key) => _keys.Contains(key);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(int key, [MaybeNullWhen(false)] out TValue value)
    {
        // Direkt im Array prüfen ist für Klassen schneller als Contains() + Array-Zugriff
        TValue? val = _values[key];
        if (val is not null)
        {
            value = val;
            return true;
        }
        value = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(int key)
    {
        if (_keys.Remove(key)) // Wenn das Bit gesetzt war
        {
            _values[key] = null; // Wichtig: Referenz für den GC freigeben!
            return true;
        }
        return false;
    }

    // Hardware-beschleunigte Eigenschaften dank Ihres BitSets
    public int Count => _keys.Count();
    public bool IsEmpty => _keys.IsEmpty();

    /// <summary>
    /// Setzt das gesamte Dictionary in Rekordzeit zurück.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        _keys.Clear();
        // Array.Clear ist in .NET hochoptimiert (Nutzt intern oft SSE2/AVX zum Nullen)
        Array.Clear(_values, 0, _values.Length);
    }

    /// <summary>
    /// Allokationsfreier KeyValuePair-Enumerator unter Verwendung des BitSet-Enumerators.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public KeyValuePairEnumerator GetEnumerator() => new(this);

    public ref struct KeyValuePairEnumerator
    {
        private readonly Dictionary512<TValue> _dict;
        private BitSet512.BitSet512Enumerator _bitEnumerator;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal KeyValuePairEnumerator(Dictionary512<TValue> dict)
        {
            _dict = dict;
            _bitEnumerator = dict._keys.GetEnumerator();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _bitEnumerator.MoveNext();

        public readonly KeyValuePair<int, TValue> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int key = _bitEnumerator.Current;
                // Da der BitEnumerator nur gültige Keys liefert, ist das ! hier sicher.
                return new KeyValuePair<int, TValue>(key, _dict._values[key]!);
            }
        }
    }
}
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace CityGmlGeometry;

public struct Dictionary128Int
{
    private BitSet128 _keys;

    // Inline-Speicher für 128 Integers (Direkt auf dem Stack/im Elternobjekt)
    // C# 12/13 Inline Arrays erlauben dies komplett allokationsfrei
    private InlineBuffer128 _values;

    public int this[int key]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get
        {
            // Bei Werttypen MÜSSEN wir zuerst das BitSet prüfen, 
            // da eine 0 im Array ein valider Wert oder ein leerer Slot sein kann.
            return !_keys.Contains(key) ? throw new KeyNotFoundException($"Key {key} wurde nicht gefunden.") : _values[key];
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            _keys.Add(key);
            _values[key] = value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool ContainsKey(int key) => _keys.Contains(key);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetValue(int key, out int value)
    {
        if (_keys.Contains(key))
        {
            value = _values[key];
            return true;
        }
        value = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(int key)
    {
        if (_keys.Remove(key))
        {
            // Bei int müssen wir den Slot nicht nullen (kein GC-Release nötig),
            // da das BitSet diesen Slot nun ohnehin als "tot" maskiert.
            return true;
        }
        return false;
    }

    public readonly int Count => _keys.Count();
    public readonly bool IsEmpty => _keys.IsEmpty();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        // Ein Clear() erfordert KEIN Nullen des int-Arrays! 
        // Es reicht völlig, das BitSet zu nullen. Die alten int-Werte 
        // sind damit sofort "gelöscht", da sie nie wieder ausgelesen werden können.
        _keys.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    public readonly KeyValuePairEnumerator GetEnumerator() => new(in this);

    // --- Der allokations- und kopierfreie Enumerator ---
    public ref struct KeyValuePairEnumerator
    {
        // Wir speichern eine direkte Speicherreferenz auf das 528-Byte-Struct
        private readonly ref readonly Dictionary128Int _dict;
        private BitSet128.BitSet128Enumerator _bitEnumerator;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal KeyValuePairEnumerator(in Dictionary128Int dict)
        {
            _dict = ref dict; // Referenz-Zuweisung ohne Daten zu kopieren!
            _bitEnumerator = dict._keys.GetEnumerator();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _bitEnumerator.MoveNext();

        public readonly KeyValuePair<int, int> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int key = _bitEnumerator.Current;
                return new KeyValuePair<int, int>(key, _dict._values[key]);
            }
        }
    }

    // Hilfsstruktur für ein allokationsfreies Inline-Array im Struct selbst
    [System.Runtime.CompilerServices.InlineArray(128)]
    private struct InlineBuffer128
    {
        private int _element0;
    }
}

public class Dictionary128<TValue> where TValue : class
{
    private BitSet128 _keys;
    private readonly TValue?[] _values = new TValue?[128];

    /// <summary>
    /// Schneller Indexer. Verursacht beim Lesen KEINEN BitSet-Overhead.
    /// </summary>
    public TValue this[int key]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // Direktes Auslesen aus dem 128er Array – unschlagbar schnell.
            // Der JIT-Compiler optimiert den Bound-Check (0-127) perfekt.
            TValue? value = _values[key] ?? throw new KeyNotFoundException($"Key {key} wurde nicht gefunden.");
            return value;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _keys.Add(key);       // Setzt das Bit hocheffizient via UInt128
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

    // Hardware-beschleunigte Eigenschaften dank Ihres UInt128-BitSets
    public int Count => _keys.Count();
    public bool IsEmpty => _keys.IsEmpty();

    /// <summary>
    /// Setzt das gesamte Dictionary in Rekordzeit zurück.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        _keys.Clear();
        // Bei nur 128 Elementen ist Array.Clear extrem billig
        Array.Clear(_values, 0, _values.Length);
    }

    /// <summary>
    /// Allokationsfreier KeyValuePair-Enumerator unter Verwendung des BitSet-Enumerators.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public KeyValuePairEnumerator GetEnumerator() => new(this);

    public ref struct KeyValuePairEnumerator
    {
        private readonly Dictionary128<TValue> _dict;
        private BitSet128.BitSet128Enumerator _bitEnumerator;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal KeyValuePairEnumerator(Dictionary128<TValue> dict)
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
            TValue? value = _values[key] ?? throw new KeyNotFoundException($"Key {key} wurde nicht gefunden.");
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
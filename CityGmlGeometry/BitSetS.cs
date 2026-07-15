using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace CityGmlGeometry;

public static class BitSetS
{
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int Count(ReadOnlySpan<ulong> chunks)
    {
        int count = 0;
        for (int i = 0; i < chunks.Length; i++)
        {
            count += BitOperations.PopCount(chunks[i]);
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsEmpty(ReadOnlySpan<ulong> chunks)
    {
        for (int i = 0; i < chunks.Length; i++)
        {
            if (chunks[i] != 0UL)
                return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Any(ReadOnlySpan<ulong> chunks)
    {
        for (int i = 0; i < chunks.Length; i++)
        {
            if (chunks[i] != 0UL)
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool IsSet(ReadOnlySpan<ulong> chunks, int index)
    {
        int chunkIdx = index >> 6;
        return index >= 0 && chunkIdx < chunks.Length && (chunks[chunkIdx] & (1UL << (index & 63))) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Contains(ReadOnlySpan<ulong> chunks, int bitIndex) => IsSet(chunks, bitIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool Overlaps(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        int minChunks = Math.Min(left.Length, right.Length);
        for (int i = 0; i < minChunks; i++)
        {
            if ((left[i] & right[i]) != 0UL)
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static void Union(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right, Span<ulong> destination)
    {
        int maxChunks = Math.Max(left.Length, right.Length);
        if (destination.Length < maxChunks)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        destination.Clear();
        for (int i = 0; i < maxChunks; i++)
        {
            ulong leftChunk = i < left.Length ? left[i] : 0UL;
            ulong rightChunk = i < right.Length ? right[i] : 0UL;
            destination[i] = leftChunk | rightChunk;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static void Intersect(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right, Span<ulong> destination)
    {
        int minChunks = Math.Min(left.Length, right.Length);
        if (destination.Length < minChunks)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        destination.Clear();
        for (int i = 0; i < minChunks; i++)
        {
            destination[i] = left[i] & right[i];
        }
    }

   [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetFirst(ReadOnlySpan<ulong> chunks, out int first)
    {
        for (int i = 0; i < chunks.Length; i++)
        {
            ulong chunk = chunks[i];
            if (chunk != 0UL)
            {
                first = (i << 6) + BitOperations.TrailingZeroCount(chunk);
                return true;
            }
        }

        first = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetLast(ReadOnlySpan<ulong> chunks, out int last)
    {
        for (int i = chunks.Length - 1; i >= 0; i--)
        {
            ulong chunk = chunks[i];
            if (chunk != 0UL)
            {
                int lzc = BitOperations.LeadingZeroCount(chunk);
                int highestBitInChunk = 63 - lzc;
                last = (i << 6) + highestBitInChunk;
                return true;
            }
        }

        last = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int CopyTo(ReadOnlySpan<ulong> chunks, Span<int> destination, int? count = null)
    {
        int actualCount = count ?? Count(chunks);
        if (destination.Length < actualCount)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        int index = 0;
        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
        {
            ulong chunk = chunks[chunkIndex];
            int baseBitIndex = chunkIndex << 6;

            while (chunk != 0UL)
            {
                int tzc = BitOperations.TrailingZeroCount(chunk);
                destination[index++] = baseBitIndex + tzc;
                chunk &= chunk - 1UL;
            }
        }

        return actualCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int[] ToArray(ReadOnlySpan<ulong> chunks)
    {
        int count = Count(chunks);
        if (count == 0)
            return [];

        int[] array = new int[count];
        CopyTo(chunks, array, count);
        return array;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong[] Clone(ReadOnlySpan<ulong> chunks)
    {
        var result = new ulong[chunks.Length];
        chunks.CopyTo(result);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Equals(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        int minLength = Math.Min(left.Length, right.Length);
        if (!left[..minLength].SequenceEqual(right[..minLength]))
            return false;

        for (int i = minLength; i < left.Length; i++)
        {
            if (left[i] != 0UL)
                return false;
        }

        for (int i = minLength; i < right.Length; i++)
        {
            if (right[i] != 0UL)
                return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string ToString(ReadOnlySpan<ulong> chunks)
    {
        int count = Count(chunks);
        if (count == 0)
            return "{}";

        var handler = new DefaultInterpolatedStringHandler(4 + (count * 2), count);
        handler.AppendLiteral("{ ");

        bool isFirst = true;
        for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
        {
            ulong chunk = chunks[chunkIndex];
            if (chunk == 0UL)
                continue;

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

                handler.AppendFormatted(bitIndex);
                chunk &= chunk - 1UL;
            }
        }

        handler.AppendLiteral(" }");
        return handler.ToStringAndClear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSetEnumerator GetEnumerator(ReadOnlySpan<ulong> chunks) => new(chunks);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitSetUnsetEnumerator EnumerateUnset(ReadOnlySpan<ulong> chunks, int limit)
    {
        return limit < 0
            ? throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be non-negative.")
            : new BitSetUnsetEnumerator(chunks, limit);
    }

    public ref struct BitSetEnumerator
    {
        // Geändert: Hält jetzt einen hocheffizienten ReadOnlySpan statt des Arrays
        private readonly ReadOnlySpan<ulong> _chunks;
        private int _chunkIndex;
        private ulong _currentChunk;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSetEnumerator(ReadOnlySpan<ulong> chunks)
        {
            _chunks = chunks; // Allokationsfreie Zuweisung des Spans
            _chunkIndex = 0;
            _current = -1;
            _currentChunk = _chunks.Length > 0 ? _chunks[0] : 0UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public bool MoveNext()
        {
            while (_currentChunk == 0UL)
            {
                _chunkIndex++;
                if (_chunkIndex >= _chunks.Length)
                    return false;

                _currentChunk = _chunks[_chunkIndex];
            }

            int tzc = BitOperations.TrailingZeroCount(_currentChunk);
            _current = (_chunkIndex << 6) + tzc;
            _currentChunk &= _currentChunk - 1UL; // BLSR-Trick
            return true;
        }

        public readonly int Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }
    }

    public ref struct BitSetUnsetEnumerator
    {
        // Geändert: Hält jetzt einen hocheffizienten ReadOnlySpan statt des Arrays
        private readonly ReadOnlySpan<ulong> _chunks;
        private readonly int _limit;
        private int _current;
        private int _chunkIndex;
        private ulong _currentChunk;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BitSetUnsetEnumerator(ReadOnlySpan<ulong> chunks, int limit)
        {
            _chunks = chunks;
            _limit = limit;
            _current = -1;
            _chunkIndex = 0;

            if (_chunks.Length > 0)
            {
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
            int baseBitIndex = _chunkIndex << 6;
            int remainingBits = _limit - baseBitIndex;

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
                    _currentChunk = ~_chunks[_chunkIndex];

                    int remainingBits = _limit - nextBaseBitIndex;
                    if (remainingBits < 64)
                    {
                        _currentChunk &= (1UL << remainingBits) - 1UL;
                    }
                }
                else
                {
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
}

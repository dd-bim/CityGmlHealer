using System.Runtime.CompilerServices;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

public readonly struct SubHalfEdgeNextRingEnumerable(SubHalfEdge anchor)
{
    public Enumerator GetEnumerator() => new(anchor);

    public int Count()
    {
        if (anchor == null) return 0;
        int count = 0;
        var current = anchor;
        do
        {
            count++;
            current = current.Next;
        } while (current != anchor);
        return count;
    }

    public struct Enumerator
    {
        private readonly SubHalfEdge _start;
        private SubHalfEdge _current;
        private bool _started;

        internal Enumerator(SubHalfEdge start)
        {
            _start = start;
            _current = start;
            _started = false;
        }

        public readonly SubHalfEdge Current => _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (!_started)
            {
                _started = true;
                return true;
            }
            _current = _current.Next;
            return _current != _start;
        }
    }
}

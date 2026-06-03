using System.Runtime.CompilerServices;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

public readonly struct SubHalfEdgeRightStarEnumerable(SubHalfEdge incident)
{
    public Enumerator GetEnumerator() => new(incident);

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
            _current = _current.Right;
            return _current != _start;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace CityGMLBuildingPartHealer.Topology2D;

public readonly struct SubHalfEdgeNextRingEnumerable(SubHalfEdge anchor) // Das "Container"-Struct
{

    // Das ermöglicht: foreach (var edge in face.Edges)
    public Enumerator GetEnumerator() => new(anchor);

    // Hilfsmethode für den schnellen Count (Zero Alloc)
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

    public struct Enumerator // Das eigentliche "Cursor"-Struct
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

public readonly struct SubHalfEdgeRightStarEnumerable(SubHalfEdge incident) // Das "Container"-Struct
{

    // Das ermöglicht: foreach (var edge in face.Edges)
    public Enumerator GetEnumerator() => new(incident);

    public struct Enumerator // Das eigentliche "Cursor"-Struct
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
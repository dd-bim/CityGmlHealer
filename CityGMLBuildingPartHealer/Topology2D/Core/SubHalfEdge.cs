using CityGmlGeometry;

using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Represents a subdivided half-edge used during partition reconstruction.
/// </summary>
public class SubHalfEdge(int id)
{
    public readonly int Id = id;
    public SubVertex Origin = null!;
    public Fraction Position;
    public SubHalfEdge Prev = null!;
    public SubHalfEdge Next = null!;
    public SubHalfEdge Twin = null!;
    public HalfEdge Parent = null!;
    public Face Face = null!;

    public SubVertex Destination => Twin.Origin;
    public SubHalfEdge Left => Prev.Twin;
    public SubHalfEdge Right => Twin.Next;
    public SubHalfEdge? CollinearNext
    {
        get
        {
            var candidate = Next;
            while (candidate.Twin != this)
            {
                if (candidate.Parent == Parent)
                    return candidate;
                candidate = candidate.Right;
            }
            return null;
        }
    }
    public SubHalfEdge? CollinearPrev
    {
        get
        {
            var candidate = Prev;
            while (candidate.Twin != this)
            {
                if (candidate.Parent == Parent)
                    return candidate;
                candidate = candidate.Twin.Prev;
            }
            return null;
        }
    }
    public Vector128<long> Source => Parent.Origin.Coordinate;
    public Vector128<long> Target => Parent.Twin.Origin.Coordinate;
    public (Vector128<long> src, Vector128<long> tgt) Segment
    {
        get
        {
            var parent = Parent;
            return (parent.Origin.Coordinate, parent.Twin.Origin.Coordinate);
        }
    }
    public bool IsFixed => Parent.IsFixed;

    public Vector128<double> Vector => Destination.Point - Origin.Point;

    public SubHalfEdgeRightStarEnumerable SubHalfEdgesStar => new(this);
}

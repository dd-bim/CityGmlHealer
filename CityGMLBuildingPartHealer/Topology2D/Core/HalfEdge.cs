using CityGmlGeometry;

using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;

/// <summary>
/// Represents a directed half-edge in the DCEL topology.
/// </summary>
public class HalfEdge(int id)
{
    public readonly int Id = id;
    public Vertex Origin = null!;
    public HalfEdge Twin = null!;
    public SubHalfEdge FirstSub = null!;
    public bool IsFixed;

    public Vertex Destination => Next?.Origin ?? Twin.Origin;
    public HalfEdge Next => Twin.FirstSub.Twin.Next.Parent;
    public HalfEdge Prev => FirstSub.Prev.Parent;
    public Vector128<long> Source => Origin.Coordinate;
    public Vector128<long> Target => Twin.Origin.Coordinate;

    public Vector128<long> Vector => Target - Source;
}

using CityGmlGeometry;

using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Represents a coarse vertex in the partition topology.
/// </summary>
public class Vertex(int id)
{
    public readonly int Id = id;
    public Vector128<long> Coordinate;
    public SubVertex SubVertex = null!;
    public HalfEdge Incident => SubVertex.Incident.Parent;
    public Vector128<double> Point => SubVertex.Point;
}

using CityGmlGeometry;

using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;

/// <summary>
/// Represents a subdivision vertex used by the DCEL topology.
/// </summary>
public class SubVertex(int id)
{
    public readonly int Id = id;
    public Vertex? Vertex = null;
    public SubHalfEdge Incident = null!;
    public Vector128<double> Point;

    public SubHalfEdgeRightStarEnumerable IncidentSubHalfEdges => new(Incident);
}

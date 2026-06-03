namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Represents a directed edge between two vertex indices.
/// </summary>
public readonly record struct OrientedEdge(int Source, int Target)
{
    /// <summary>
    /// Gets the same edge with reversed direction.
    /// </summary>
    public OrientedEdge Flipped => new(Target, Source);
}
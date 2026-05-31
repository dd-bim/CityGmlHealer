using System;
using System.Collections.Generic;
using System.Text;

namespace CityGMLBuildingPartHealer.Topology2D;

public readonly record struct OrientedEdge(int Source, int Target)
{
    public OrientedEdge Flipped => new(Target, Source);
}
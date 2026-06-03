using CityGmlGeometry;

using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;

/// <summary>
/// Represents a face in the topology graph.
/// </summary>
public class Face(int id)
{
    public readonly int Id = id;
    public SubHalfEdge Anchor = null!;
    public bool IsTriangle => Anchor != null && Anchor.Next.Next.Next == Anchor;

    public SubHalfEdgeNextRingEnumerable Boundary => new(Anchor);

    public double Area2()
    {
        var start = Anchor;
        var current = start.Next;
        var prev = current.Prev;
        if (prev == current.Next)
        {
            var a = start.Origin.Point;
            var b = current.Origin.Point;
            var c = prev.Origin.Point;
            double
                x0 = a.ToScalar(), y0 = a.GetElement(1),
                x1 = b.ToScalar(), y1 = b.GetElement(1),
                x2 = c.ToScalar(), y2 = c.GetElement(1),
                t1 = (x0 - x2) * (y1 - y0);
            return double.FusedMultiplyAdd(x1 - x0, y2 - y0, t1);
        }
        else
        {
            var pStart = start.Origin.Point;
            double firstx = pStart.ToScalar();
            double firsty = pStart.GetElement(1);

            double prevx = firstx;
            double prevy = firsty;
            double area = 0;

            while (current != start)
            {
                var p = current.Origin.Point;
                double x = p.ToScalar();
                double y = p.GetElement(1);

                area = double.FusedMultiplyAdd(prevx - x, prevy + y, area);

                prevx = x;
                prevy = y;
                current = current.Next;
            }
            area = double.FusedMultiplyAdd(prevx - firstx, prevy + firsty, area);
            return area;
        }
    }

    public static double CombinedArea(List<Face> faces)
    {
        double doubleArea = 0.0;
        var span = CollectionsMarshal.AsSpan(faces);
        foreach (var face in span)
        {
            doubleArea += face.Area2();
        }
        return doubleArea * 0.5;
    }
}

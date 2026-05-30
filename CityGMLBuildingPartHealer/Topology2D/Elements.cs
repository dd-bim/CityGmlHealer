using CityGmlGeometry;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

using static System.Runtime.InteropServices.JavaScript.JSType;

namespace CityGMLBuildingPartHealer.Topology2D;

public class Vertex(int id)
{
    public readonly int Id = id;
    public Vector128<long> Coordinate;
    public SubVertex SubVertex = null!;
    public HalfEdge Incident => SubVertex.Incident.Parent;
    public Vector128<double> Point => SubVertex.Point;
}

public class SubVertex(int id)
{
    public readonly int Id = id;
    public Vertex? Vertex = null;
    public SubHalfEdge Incident = null!;
    public Vector128<double> Point;

    public SubHalfEdgeRightStarEnumerable IncidentSubHalfEdges => new(Incident);
}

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

            // Wir starten beim zweiten Element
            while (current != start)
            {
                var p = current.Origin.Point;
                double x = p.ToScalar();
                double y = p.GetElement(1);

                // Trapezformel direkt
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
        // Spans sind in .NET 10 extrem schnell zu summieren
        var span = CollectionsMarshal.AsSpan(faces);
        foreach (var face in span)
        {
            doubleArea += face.Area2();
        }
        return doubleArea * 0.5;
    }

}

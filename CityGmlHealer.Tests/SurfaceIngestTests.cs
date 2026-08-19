using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlGeometry.Planes;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class SurfaceIngestTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void WindingClassificationUsesDirectedRingsInsteadOfXmlHierarchy()
    {
        Vector256<double>[] points =
        [
            P(0, 0), P(10, 0), P(10, 10), P(0, 10),
            P(3, 3), P(3, 7), P(7, 7), P(7, 3),
        ];
        var mesh = new SolidMesh(points, Vector256<double>.Zero);
        int[] identity = [.. Enumerable.Range(0, points.Length)];
        mesh.SetVertexMap(new VertexMap(identity, [.. Enumerable.Range(0, points.Length + 1)], identity));

        var indices = new BitSet();
        for (int index = 0; index < points.Length; index++) indices.Set(index);
        Assert.IsTrue(PlaneFit.TryHorizontal(
            in Precision, points, indices, out var plane, indices));

        var block = new SurfaceBlock
        {
            Index = new BlockId(0),
            SourceSurfaceIndex = 0,
            SurfaceType = SurfaceType.Roof,
            Start = new TriangleId(0),
            Plane = plane,
        };
        mesh.Blocks.Add(block);

        // Absichtlich vertauschte XML-Rollen: der kleine Ring steht als Exterior, der große als
        // Hole. Ihre gerichteten Winding-Übergänge beschreiben trotzdem eindeutig den Außenbereich
        // abzüglich des inneren Quadrats.
        var smallClockwise = new VertexRing([new(4), new(5), new(6), new(7)], [4, 5, 6, 7]);
        var largeCounterClockwise = new VertexRing([new(0), new(1), new(2), new(3)], [0, 1, 2, 3]);
        var data = new SurfaceRingData(plane,
            [new SurfacePolygonData(smallClockwise, [largeCounterClockwise])], SurfaceType.Roof);

        Assert.IsTrue(SurfaceIngest.TryIngestOne(in Precision, mesh, block, data));

        double area = 0;
        foreach (var triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            var a = mesh.GetSurfacePoint(block, new VertexId(mesh.TriVerts[triangle.Edge(0)]));
            var b = mesh.GetSurfacePoint(block, new VertexId(mesh.TriVerts[triangle.Edge(1)]));
            var c = mesh.GetSurfacePoint(block, new VertexId(mesh.TriVerts[triangle.Edge(2)]));
            area += Math.Sqrt(Vector256.Dot((b - a).CrossProduct(c - a),
                (b - a).CrossProduct(c - a))) * 0.5;
        }
        Assert.AreEqual(84.0, area, 1e-9);
        Assert.HasCount(1, block.ExteriorBoundaryRingStarts);
        Assert.HasCount(1, block.InteriorBoundaryRingStarts);

        static Vector256<double> P(double x, double y)
            => Vector256.Create(x, y, 0.0, 0.0);
    }
}

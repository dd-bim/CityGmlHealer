using CityGmlGeometry;
using CityGmlGeometry.Planes;
using CityGmlHealer.Grid;
using CityGmlHealer.Mesh;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class SolidMeshInsertTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void InsertPointSplitsExistingInnerEdgeWithoutDegenerateTriangles()
    {
        Vector128<double>[] points =
        [
            Vector128.Create(0.0, 0.0),
            Vector128.Create(10.0, 0.0),
            Vector128.Create(0.0, 10.0),
            Vector128.Create(2.0, 2.0),
            Vector128.Create(1.0, 1.0),
        ];
        var mesh = CreateMesh(points, out var gridPoints);
        mesh.BuildInitialTriangle(V(0), V(1), V(2));
        Assert.IsTrue(mesh.InsertPoint(V(3)));
        Assert.IsTrue(HasEdge(mesh, V(0), V(3)));
        int triangleCountBeforeSplit = mesh.TriangleCount;

        Assert.IsTrue(mesh.InsertPoint(V(4)));

        Assert.AreEqual(triangleCountBeforeSplit + 2, mesh.TriangleCount);
        Assert.IsFalse(HasEdge(mesh, V(0), V(3)));
        Assert.IsTrue(HasEdge(mesh, V(0), V(4)));
        Assert.IsTrue(HasEdge(mesh, V(4), V(3)));
        Assert.IsTrue(mesh.TryConstrainSegment(V(0), V(4)));
        Assert.IsTrue(mesh.TryConstrainSegment(V(4), V(3)));
        Assert.IsGreaterThanOrEqualTo(0, mesh.FindFixedEdge(V(0), V(4)).Value);
        Assert.IsGreaterThanOrEqualTo(0, mesh.FindFixedEdge(V(4), V(3)).Value);
        AssertMeshInvariants(mesh, gridPoints, expectedRealTriangles: 5, expectedGhostTriangles: 3);
    }

    [TestMethod]
    public void InsertPointSplitsHullEdgeAndPreservesGhostFan()
    {
        Vector128<double>[] points =
        [
            Vector128.Create(0.0, 0.0),
            Vector128.Create(10.0, 0.0),
            Vector128.Create(0.0, 10.0),
            Vector128.Create(5.0, 0.0),
        ];
        var mesh = CreateMesh(points, out var gridPoints);
        mesh.BuildInitialTriangle(V(0), V(1), V(2));

        Assert.IsTrue(mesh.InsertPoint(V(3)));

        Assert.AreEqual(6, mesh.TriangleCount);
        Assert.IsFalse(HasEdge(mesh, V(0), V(1)));
        Assert.IsTrue(HasEdge(mesh, V(0), V(3)));
        Assert.IsTrue(HasEdge(mesh, V(3), V(1)));
        Assert.IsTrue(mesh.TryConstrainSegment(V(0), V(3)));
        Assert.IsTrue(mesh.TryConstrainSegment(V(3), V(1)));
        Assert.IsGreaterThanOrEqualTo(0, mesh.FindFixedEdge(V(0), V(3)).Value);
        Assert.IsGreaterThanOrEqualTo(0, mesh.FindFixedEdge(V(3), V(1)).Value);
        AssertMeshInvariants(mesh, gridPoints, expectedRealTriangles: 2, expectedGhostTriangles: 4);
    }

    [TestMethod]
    public void InsertPointRejectsExistingGridVertexWithoutMutatingMesh()
    {
        Vector128<double>[] points =
        [
            Vector128.Create(0.0, 0.0),
            Vector128.Create(10.0, 0.0),
            Vector128.Create(0.0, 10.0),
            Vector128.Create(0.0, 0.0),
        ];
        var mesh = CreateMesh(points, out var gridPoints);
        mesh.BuildInitialTriangle(V(0), V(1), V(2));

        Assert.IsFalse(mesh.InsertPoint(V(3)));

        Assert.AreEqual(4, mesh.TriangleCount);
        AssertMeshInvariants(mesh, gridPoints, expectedRealTriangles: 1, expectedGhostTriangles: 3);
    }

    [TestMethod]
    public void TopologySnapshotRestoreRemovesBlocksAddedAfterCapture()
    {
        // Regression: HoleClosing in EmbeddedAppendageMerge-Pre-Commit kann neue SurfaceBlocks
        // anhängen. Ohne Truncation blieben Waisen nach Rollback und Export scheiterte an
        // fixed-ring-invalid (DDn 14 Gebäude).
        Vector128<double>[] points =
        [
            Vector128.Create(0.0, 0.0),
            Vector128.Create(10.0, 0.0),
            Vector128.Create(0.0, 10.0),
        ];
        var mesh = CreateMesh(points, out _);
        mesh.BuildInitialTriangle(V(0), V(1), V(2));

        var original = new SurfaceBlock
        {
            Index = new BlockId(0),
            SourceSurfaceIndex = 0,
            SurfaceType = CityGmlElements.Elements.SurfaceType.Wall,
            Start = new TriangleId(0),
            Plane = default,
        };
        mesh.Blocks.Add(original);
        int triCountBefore = mesh.TriangleCount;

        var snap = mesh.CaptureTopologySnapshot();
        Assert.AreEqual(1, mesh.Blocks.Count);

        var orphan = new SurfaceBlock
        {
            Index = new BlockId(1),
            SourceSurfaceIndex = -1,
            SurfaceType = CityGmlElements.Elements.SurfaceType.None,
            Start = new TriangleId(0),
            Plane = default,
        };
        mesh.Blocks.Add(orphan);
        mesh.AddGeneratedVertex(Vector256.Create(1.0, 1.0, 1.0, 0.0));
        Assert.AreEqual(2, mesh.Blocks.Count);
        Assert.AreEqual(1, mesh.GeneratedVertexCount);

        mesh.RestoreTopologySnapshot(snap);

        Assert.AreEqual(1, mesh.Blocks.Count);
        Assert.AreSame(original, mesh.Blocks[0]);
        Assert.AreEqual(0, mesh.GeneratedVertexCount);
        Assert.AreEqual(triCountBefore, mesh.TriangleCount);
    }

    private static SolidMesh CreateMesh(
        Vector128<double>[] points, out Vector128<long>[] gridPoints)
    {
        var sourcePoints = points.Select(static point =>
            Vector256.Create(point[0], point[1], 0.0, 0.0)).ToArray();
        var vertexOfPoint = Enumerable.Range(0, points.Length).ToArray();
        var offsets = Enumerable.Range(0, points.Length + 1).ToArray();
        var mesh = new SolidMesh(sourcePoints, Vector256<double>.Zero);
        mesh.SetVertexMap(new VertexMap(vertexOfPoint, offsets, [.. vertexOfPoint]));

        var min = points.Aggregate(Vector128.Create(double.MaxValue), Vector128.Min);
        var max = points.Aggregate(Vector128.Create(double.MinValue), Vector128.Max);
        Assert.IsTrue(FixedGrid.TryDetermine(in Precision, min, max, out var grid));
        mesh.BeginInsertionSession(BlockId.None, default(Plane), grid);

        gridPoints = new Vector128<long>[points.Length];
        for (int vertex = 0; vertex < points.Length; vertex++)
        {
            gridPoints[vertex] = grid.ToGrid(points[vertex]);
            mesh.RegisterGridPoint(V(vertex), gridPoints[vertex]);
        }
        return mesh;
    }

    /// <summary>Kurzform für einen typsicheren <see cref="VertexId"/>-Literal im Testcode.</summary>
    private static VertexId V(int value) => new(value);

    private static bool HasEdge(SolidMesh mesh, VertexId a, VertexId b)
    {
        for (int triangleValue = 0; triangleValue < mesh.TriangleCount; triangleValue++)
        {
            var triangle = new TriangleId(triangleValue);
            if (mesh.DeletedTriangles.Contains(triangle)) continue;
            for (int corner = 0; corner < 3; corner++)
            {
                var edge = triangle.Edge(corner);
                var origin = mesh.OriginVertex(edge);
                var destination = mesh.DestVertex(edge);
                if ((origin == a && destination == b) || (origin == b && destination == a))
                    return true;
            }
        }
        return false;
    }

    private static void AssertMeshInvariants(SolidMesh mesh, Vector128<long>[] points,
        int expectedRealTriangles, int expectedGhostTriangles)
    {
        int realTriangles = 0;
        int ghostTriangles = 0;
        for (int triangleValue = 0; triangleValue < mesh.TriangleCount; triangleValue++)
        {
            var triangle = new TriangleId(triangleValue);
            if (mesh.DeletedTriangles.Contains(triangle)) continue;
            bool ghost = mesh.IsGhostTriangle(triangle);
            if (ghost)
            {
                ghostTriangles++;
                Assert.AreEqual(SolidMesh.GhostVertex, mesh.TriVerts[triangle.Edge(SolidMesh.GhostCorner)]);
                Assert.AreNotEqual(SolidMesh.GhostVertex, mesh.TriVerts[triangle.Edge(0)]);
                Assert.AreNotEqual(SolidMesh.GhostVertex, mesh.TriVerts[triangle.Edge(1)]);
            }
            else
            {
                realTriangles++;
                int a = mesh.TriVerts[triangle.Edge(0)];
                int b = mesh.TriVerts[triangle.Edge(1)];
                int c = mesh.TriVerts[triangle.Edge(2)];
                Assert.IsGreaterThan(0, VectorExtensions.DeterminantSign(points[a], points[b], points[c]));
            }

            for (int corner = 0; corner < 3; corner++)
            {
                var edge = triangle.Edge(corner);
                var twin = mesh.Twin(edge);
                Assert.IsGreaterThanOrEqualTo(0, twin.Value);
                Assert.IsLessThan(mesh.TriangleCount * 3, twin.Value);
                Assert.IsFalse(mesh.DeletedTriangles.Contains(SolidMesh.TriangleOf(twin)));
                Assert.AreEqual(edge, mesh.Twin(twin));
                Assert.AreEqual(mesh.OriginVertex(edge), mesh.DestVertex(twin));
                Assert.AreEqual(mesh.DestVertex(edge), mesh.OriginVertex(twin));
            }
        }

        Assert.AreEqual(expectedRealTriangles, realTriangles);
        Assert.AreEqual(expectedGhostTriangles, ghostTriangles);
    }
}

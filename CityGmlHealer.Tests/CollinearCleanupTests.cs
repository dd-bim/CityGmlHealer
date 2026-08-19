using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class CollinearCleanupTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void RemovesSharedCollinearVertexFromBothSurfacesAndKeepsSolidClosed()
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("collinear-box.gml", TestData.CityModel(
            TestData.Building("collinear-box", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        BuildingPart part = ReadPart(path);
        var building = Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, building, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, building, rings));
        Assert.IsTrue(Stitching.TryStitchAll(mesh, out var openEdges));
        Assert.HasCount(0, openEdges);

        int middleVertex = FindVertex(mesh, Vector256.Create(-5.0, -5.0, 0.0, 0.0));
        Assert.IsGreaterThanOrEqualTo(0, middleVertex);
        Assert.IsTrue(IsUsed(mesh, middleVertex));
        Assert.AreEqual(9, CountUsedRealVertices(mesh));

        Assert.IsTrue(CollinearCleanup.TrySimplifySolidEdges(in Precision, mesh));

        Assert.IsFalse(IsUsed(mesh, middleVertex));
        Assert.AreEqual(8, CountUsedRealVertices(mesh));
        Assert.IsTrue(Stitching.TryStitchAll(mesh, out openEdges));
        Assert.HasCount(0, openEdges);
    }

    private static BuildingPart ReadPart(string path)
    {
        Assert.IsTrue(ReadCityGml.TryOpenCityGmlFile(
            in Precision, path, [], out var reader, out _));
        using (reader)
        {
            Assert.IsTrue(reader.TryReadNext(out var building));
            Assert.IsFalse(reader.TryReadNext(out _));
            Assert.IsTrue(reader.Succeeded, reader.Result.Log);
            return building.BuildingParts[0];
        }
    }

    private static int FindVertex(SolidMesh mesh, Vector256<double> point)
    {
        for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
        {
            var difference = mesh.GetSearchPoint(new VertexId(vertex)) - point;
            if (Vector256.Dot(difference, difference) < 1e-20)
                return vertex;
        }
        return -1;
    }

    private static bool IsUsed(SolidMesh mesh, int vertex)
    {
        for (int triangle = 0; triangle < mesh.TriangleCount; triangle++)
        {
            if (mesh.DeletedTriangles.Contains(triangle)) continue;
            int first = triangle * 3;
            if (mesh.TriVerts[first] == vertex || mesh.TriVerts[first + 1] == vertex
                || mesh.TriVerts[first + 2] == vertex)
                return true;
        }
        return false;
    }

    private static int CountUsedRealVertices(SolidMesh mesh)
    {
        var used = new BitSet(mesh.VertexCount);
        for (int triangle = 0; triangle < mesh.TriangleCount; triangle++)
        {
            if (mesh.DeletedTriangles.Contains(triangle)) continue;
            int first = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int vertex = mesh.TriVerts[first + corner];
                if (vertex != SolidMesh.GhostVertex) used.Set(vertex);
            }
        }
        return used.Count;
    }
}

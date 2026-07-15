using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlHealer.Export;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class SurfaceExportTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void ExportsMultipleExteriorRingsAsPolygonsOfOneSurface()
    {
        const string geometry = """
            <bldg:boundedBy><bldg:RoofSurface gml:id="multi-roof">
              <gen:stringAttribute name="surface-class"><gen:value>keep-me</gen:value></gen:stringAttribute>
              <bldg:lod2MultiSurface><gml:MultiSurface>
                <gml:surfaceMember><gml:Polygon gml:id="first">
                  <gml:exterior><gml:LinearRing><gml:posList>0 0 5 2 0 5 2 2 5 0 2 5 0 0 5</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon></gml:surfaceMember>
                <gml:surfaceMember><gml:Polygon gml:id="second">
                  <gml:exterior><gml:LinearRing><gml:posList>3 0 5 5 0 5 5 2 5 3 2 5 3 0 5</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon></gml:surfaceMember>
              </gml:MultiSurface></bldg:lod2MultiSurface>
            </bldg:RoofSurface></bldg:boundedBy>
            """;
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("multi-export.gml", TestData.CityModel(
            TestData.Building("multi-export", TestData.BuildingPart(geometry, "part"), "1000")));
        BuildingPart original = ReadPart(path);
        var mesh = new SolidMesh(original.Points, original.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, original, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, original, rings));
        Assert.HasCount(2, mesh.Blocks);
        Assert.IsTrue(mesh.Blocks.All(static block => block.ExteriorBoundaryRingStarts.Count == 1));
        foreach (var block in mesh.Blocks)
            block.ComponentId = 0;
        Assert.IsTrue(CoordinateRepair.TryRecalculateMultiPlanePoints(in Precision, mesh));

        Assert.IsTrue(SurfaceExport.TryCreateHealedBuildingParts(
            in Precision, original, mesh, out var exported));
        Assert.HasCount(1, exported);
        Assert.HasCount(1, exported[0].Surfaces);
        var surface = exported[0].Surfaces[0];
        Assert.AreEqual("multi-roof", surface.GmlId);
        Assert.AreEqual("keep-me", surface.Attributes["surface-class"]);
        Assert.HasCount(2, surface.Polygons);
        Assert.IsTrue(surface.Polygons.All(static polygon => polygon.LinearRings.Length == 1));
        Assert.AreEqual("first__polygon_1", surface.Polygons[0].GmlId);
        Assert.AreEqual("first__polygon_2", surface.Polygons[1].GmlId);
        CollectionAssert.AreEqual(new[] { 0, 2 }, exported[0].SurfacePolygonIndices);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, exported[0].PolygonRingIndices);
        Assert.IsTrue(exported[0].HasValidLayout());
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
}

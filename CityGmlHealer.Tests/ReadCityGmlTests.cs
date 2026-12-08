using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class ReadCityGmlTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void ReadsPartsAttributesHolesOffsetsAndGeneratedIds()
    {
        using var temporary = new TemporaryDirectory();
        string xml = TestData.CityModel(TestData.Building("building-1",
            TestData.BuildingPart(TestData.ValidFiveSurfaceGeometry()), "1000"));
        string path = temporary.Write("valid.gml", xml);

        var buildings = ReadAll(path, ["1000"], out var file);

        Assert.IsTrue(file.IsValid);
        Assert.HasCount(1, buildings);
        var building = buildings[0];
        Assert.AreEqual("test-building", building.Attributes["building-class"]);
        Assert.IsTrue(building.IsValid);
        Assert.HasCount(1, building.BuildingParts);
        var part = building.BuildingParts[0];
        Assert.AreEqual("building-1__part_0", part.PartGmlId);
        Assert.AreEqual("test-part", part.Attributes["part-class"]);
        Assert.IsTrue(part.IsValid);
        Assert.IsTrue(part.Quality.Issues.Any(static issue => issue.Code == QualityCodes.MissingGmlId));
        Assert.IsTrue(part.Quality.Repairs.Any(static repair => repair.Code == QualityCodes.GeneratedGmlId));
        Assert.HasCount(5, part.Surfaces);
        Assert.AreEqual("RoofSurface-attribute", part.Surfaces[1].Attributes["surface-class"]);
        Assert.HasCount(2, part.Surfaces[1].Geometries[0].PosLists);
        CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4, 5 }, part.SurfaceGeometryIndices);
        CollectionAssert.AreEqual(new[] { 0, 1, 3, 4, 5, 6 }, part.GeometryPosListIndices);
        CollectionAssert.AreEqual(new[] { 0, 4, 8, 12, 16, 20, 24 }, part.PosListPointIndices);
        Assert.HasCount(24, part.Points);
        Assert.AreEqual(5.0, part.Anchor[0]);
        Assert.AreEqual(5.0, part.Anchor[1]);
        Assert.AreEqual(5.0, part.Anchor[2]);
        Assert.IsTrue(part.HasValidLayout());
    }

    [TestMethod]
    public void FunctionFilterSkipsRejectedGeometryAndAcceptsNormalizedCode()
    {
        using var temporary = new TemporaryDirectory();
        string rejected = TestData.Building("rejected",
            TestData.Surface("GroundSurface", "ignored", "not a coordinate list"), "9999");
        string accepted = TestData.Building("accepted", string.Empty,
            "9999", "urn:adv:usage_1000");
        string path = temporary.Write("filter.gml", TestData.CityModel(rejected, accepted));

        var buildings = ReadAll(path, ["1000"], out _);

        Assert.HasCount(1, buildings);
        Assert.AreEqual("accepted", buildings[0].GmlId);
        Assert.HasCount(1, buildings[0].BuildingParts);
        Assert.HasCount(0, buildings[0].BuildingParts[0].Points);
    }

    [TestMethod]
    [DataRow("1.0")]
    [DataRow("2.0")]
    [DataRow("3.0")]
    public void BuildingNamespaceVersionDoesNotChangeLocalNameParsing(string version)
    {
        using var temporary = new TemporaryDirectory();
        string xml = TestData.CityModel(TestData.Building("versioned", string.Empty, "1000"))
            .Replace("http://www.opengis.net/citygml/building/1.0",
                $"http://www.opengis.net/citygml/building/{version}", StringComparison.Ordinal);
        string path = temporary.Write("version.gml", xml);

        var buildings = ReadAll(path, [], out _);

        Assert.HasCount(1, buildings);
        Assert.AreEqual("versioned", buildings[0].GmlId);
    }

    [TestMethod]
    public void MissingExteriorAndInvalidPosListKeepOffsetsConsistent()
    {
        using var temporary = new TemporaryDirectory();
        const string geometry = """
            <bldg:boundedBy><bldg:GroundSurface gml:id="missing-exterior">
              <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>
                <gml:Polygon gml:id="p-missing">
                  <gml:interior><gml:LinearRing><gml:posList>0 0 0 4 0 0 4 4 0 0 4 0 0 0 0</gml:posList></gml:LinearRing></gml:interior>
                </gml:Polygon>
              </gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
            </bldg:GroundSurface></bldg:boundedBy>
            <bldg:boundedBy><bldg:WallSurface gml:id="bad-ring">
              <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>
                <gml:Polygon gml:id="p-bad"><gml:exterior><gml:LinearRing>
                  <gml:posList>0 0 0 1 0 0 1 1 0 0 2 0</gml:posList>
                </gml:LinearRing></gml:exterior></gml:Polygon>
              </gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
            </bldg:WallSurface></bldg:boundedBy>
            """;
        string path = temporary.Write("invalid.gml",
            TestData.CityModel(TestData.Building("invalid", geometry, "1000")));

        var part = ReadAll(path, [], out _)[0].BuildingParts[0];

        Assert.HasCount(4, part.Points);
        CollectionAssert.AreEqual(new[] { 0, 0, 4, 4 }, part.PosListPointIndices);
        Assert.AreEqual(ValidationStatus.Invalid, part.Surfaces[0].Geometries[0].Quality.Status);
        Assert.AreEqual(QualityCodes.GeometryMissingExterior,
            part.Surfaces[0].Geometries[0].Quality.Issues[0].Code);
        Assert.AreEqual(QualityCodes.PosListNotClosed,
            part.Surfaces[1].Geometries[0].PosLists[0].Quality.Issues[0].Code);
        Assert.IsTrue(part.HasValidLayout());
    }

    [TestMethod]
    public void MultiSurfaceImport()
    {
        using var temporary = new TemporaryDirectory();
        const string geometry = """
            <bldg:boundedBy><bldg:RoofSurface gml:id="multi">
              <bldg:lod2MultiSurface><gml:MultiSurface>
                <gml:surfaceMember><gml:Polygon>
                  <gml:exterior><gml:LinearRing><gml:posList>0 0 5 2 0 5 2 2 5 0 2 5 0 0 5</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon></gml:surfaceMember>
                <gml:surfaceMember><gml:TriangulatedSurface><gml:trianglePatches><gml:Triangle>
                  <gml:exterior><gml:LinearRing><gml:posList>3 0 5 5 0 5 5 2 5 3 2 5 3 0 5</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Triangle></gml:trianglePatches></gml:TriangulatedSurface></gml:surfaceMember>
              </gml:MultiSurface></bldg:lod2MultiSurface>
            </bldg:RoofSurface></bldg:boundedBy>
            """;
        string path = temporary.Write("multiple-polygons.gml",
            TestData.CityModel(TestData.Building("multiple-polygons", geometry, "1000")));

        var part = ReadAll(path, [], out _)[0].BuildingParts[0];
        var surface = part.Surfaces[0];

        Assert.AreEqual("multi__polygon_0", surface.Geometries[0].GmlId);
        Assert.AreEqual("multi__tin_1", surface.Geometries[1].GmlId);
        Assert.AreEqual(GeometryType.Polygon, surface.Geometries[0].GeometryType);
        Assert.AreEqual(GeometryType.TriangulatedSurface, surface.Geometries[1].GeometryType);
        Assert.HasCount(1, surface.Geometries[0].PosLists);
        CollectionAssert.AreEqual(new[] { 0, 2 }, part.SurfaceGeometryIndices);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, part.GeometryPosListIndices);
        CollectionAssert.AreEqual(new[] { 0, 4, 8 }, part.PosListPointIndices);
        Assert.HasCount(8, part.Points);
        Assert.IsTrue(part.HasValidLayout());
    }

    [TestMethod]
    public void TriangulatedSurfaceImportsEachTriangleAsIndependentRing()
    {
        // Best-effort-Import (in getesteten Realdaten bislang nicht vorgekommen):
        // jedes gml:Triangle wird ein eigener Ring ohne Außen-/Loch-Hierarchie, IsTriangulated=true.
        using var temporary = new TemporaryDirectory();
        const string geometry = """
            <bldg:boundedBy><bldg:RoofSurface gml:id="triangulated-roof">
              <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>
                <gml:TriangulatedSurface gml:id="triangulated-roof_geometry">
                  <gml:trianglePatches>
                    <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList>0 0 5 2 0 5 2 2 5 0 0 5</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
                    <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList>0 0 5 2 2 5 0 2 5 0 0 5</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
                  </gml:trianglePatches>
                </gml:TriangulatedSurface>
              </gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
            </bldg:RoofSurface></bldg:boundedBy>
            """;
        string path = temporary.Write("triangulated.gml",
            TestData.CityModel(TestData.Building("triangulated", geometry, "1000")));

        var part = ReadAll(path, [], out _)[0].BuildingParts[0];
        var geometryDto = part.Surfaces[0].Geometries[0];

        Assert.AreEqual("triangulated-roof_geometry", geometryDto.GmlId);
        Assert.AreEqual(GeometryType.TriangulatedSurface, geometryDto.GeometryType);
        Assert.HasCount(2, geometryDto.PosLists);
        Assert.IsTrue(geometryDto.PosLists.All(static posList => posList.Quality.IsValid));
        CollectionAssert.AreEqual(new[] { 0, 1 }, part.SurfaceGeometryIndices);
        CollectionAssert.AreEqual(new[] { 0, 2 }, part.GeometryPosListIndices);
        CollectionAssert.AreEqual(new[] { 0, 3, 6 }, part.PosListPointIndices);
        Assert.HasCount(6, part.Points);
        Assert.IsTrue(part.HasValidLayout());
    }

    [TestMethod]
    public void ToleratedClosingCoordinateDoesNotReplaceOrAverageRingOrigin()
    {
        using var temporary = new TemporaryDirectory();
        string geometry = TestData.Surface("GroundSurface", "ground",
            "0 0 0 2 0 0 2 2 0 0 2 0 0 0 0.04");
        string path = temporary.Write("tolerated-closure.gml",
            TestData.CityModel(TestData.Building("tolerated-closure", geometry, "1000")));

        var part = ReadAll(path, [], out _)[0].BuildingParts[0];

        Assert.HasCount(4, part.Points);
        Assert.AreEqual(0.0, part.Anchor[0] + part.Points.Span[0][0]);
        Assert.AreEqual(0.0, part.Anchor[1] + part.Points.Span[0][1]);
        Assert.AreEqual(0.0, part.Anchor[2] + part.Points.Span[0][2]);
        Assert.AreEqual(0.0, part.Min[2]);
        Assert.AreEqual(0.0, part.Max[2]);
        Assert.IsTrue(part.Surfaces[0].Geometries[0].PosLists[0].Quality.Repairs.Any(
            static repair => repair.Code == QualityCodes.PosListClosureAdjusted));
    }

    private static List<Building> ReadAll(string path, string[] functions, out CityGmlFile file)
    {
        Assert.IsTrue(ReadCityGml.TryOpenCityGmlFile(in Precision, path, functions,
            out var reader, out _));
        var buildings = new List<Building>();
        using (reader)
        {
            while (reader.TryReadNext(out var building)) buildings.Add(building);
            Assert.IsTrue(reader.Succeeded, reader.Result.Log);
            file = reader.Result;
        }
        return buildings;
    }
}

using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class SurfaceMergeTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void MergesAttributedSurfacesAndKeepsEarlierSourceMetadata()
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("attributed-merge.gml", TestData.CityModel(
            TestData.Building("attributed-merge", TestData.BuildingPart(
                TestData.ClosedBoxWithSplitAttributedSouthWallGeometry(), "box-part"), "1000")));
        BuildingPart original = ReadPart(path);

        HealingResult result = Healer.Heal(in Precision, Building.FromSingleBuildingPart(original));

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        Assert.HasCount(1, result.BuildingParts);
        var healed = result.BuildingParts[0];
        Assert.HasCount(6, healed.Surfaces);
        var south = healed.Surfaces.Single(static surface => surface.GmlId.StartsWith("south-",
            StringComparison.Ordinal));
        Assert.AreEqual("south-left", south.GmlId);
        Assert.AreEqual("keep-left", south.Attributes["surface-class"]);
        Assert.IsFalse(healed.Surfaces.Any(static surface => surface.GmlId == "south-right"));
        Assert.AreEqual(GeometryType.Polygon, south.Geometry.GeometryType);
        Assert.IsTrue(healed.HasValidLayout());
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

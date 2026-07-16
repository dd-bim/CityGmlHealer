using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class CoordinateRepairTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void HealingProducesDeterministicDecimalGridCoordinates()
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("coordinate-box.gml", TestData.CityModel(
            TestData.Building("coordinate-box", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        BuildingPart part = ReadPart(path);
        var building = Building.FromSingleBuildingPart(part);

        Assert.IsTrue(Healer.TryHeal(in Precision, building, out var firstRun));
        Assert.IsTrue(Healer.TryHeal(in Precision, building, out var secondRun));
        Assert.HasCount(1, firstRun);
        Assert.HasCount(1, secondRun);
        Assert.IsTrue(firstRun[0].HasValidLayout());
        Assert.AreEqual(firstRun[0].Points.Length, secondRun[0].Points.Length);

        double scale = double.Exp10(Precision.Decimals);
        for (int pointIndex = 0; pointIndex < firstRun[0].Points.Length; pointIndex++)
        {
            var first = firstRun[0].Points.Span[pointIndex];
            var second = secondRun[0].Points.Span[pointIndex];
            for (int coordinate = 0; coordinate < 3; coordinate++)
            {
                Assert.AreEqual(first[coordinate], second[coordinate], 0.0,
                    $"Coordinate {coordinate} of point {pointIndex} is not deterministic.");
                double scaled = first[coordinate] * scale;
                Assert.AreEqual(Math.Round(scaled, MidpointRounding.ToEven), scaled, 1e-9,
                    $"Coordinate {coordinate} of point {pointIndex} is not on the decimal grid.");
            }
        }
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

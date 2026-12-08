using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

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

    [TestMethod]
    public void HealedWallsRemainPolygonsNotTriangulatedSurfaces()
    {
        // Designziel LOD3 + Ausgleichung: Walls werden nicht als TIN exportiert.
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("wall-poly.gml", TestData.CityModel(
            TestData.Building("wall-poly", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        BuildingPart part = ReadPart(path);

        HealingResult result = Healer.Heal(in Precision, Building.FromSingleBuildingPart(part));
        Assert.IsTrue(result.Succeeded, result.ToLogString());
        foreach (var surface in result.BuildingParts[0].Surfaces)
        {
            if (surface.SurfaceType != SurfaceType.Wall)
                continue;
            Assert.AreEqual(GeometryType.Polygon, surface.Geometries[0].GeometryType, surface.GmlId);
        }
    }

    [TestMethod]
    public void GableRoofsStaySeparateAndPlanarPolygonsWhenPossible()
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("gable-coord.gml", TestData.CityModel(
            TestData.Building("gable-coord", TestData.BuildingPart(
                TestData.ClosedGableWithTwoRoofPlanesGeometry(), "part"), "1000")));
        BuildingPart part = ReadPart(path);

        HealingResult result = Healer.Heal(in Precision, Building.FromSingleBuildingPart(part));
        Assert.IsTrue(result.Succeeded, result.ToLogString());
        var roofs = result.BuildingParts[0].Surfaces
            .Where(static s => s.SurfaceType == SurfaceType.Roof).ToArray();
        Assert.HasCount(2, roofs);
        Assert.IsTrue(roofs.All(static s => s.Geometries[0].GeometryType == GeometryType.Polygon));
    }

    [TestMethod]
    public void ClosedBoxWallsLinkToGroundEdgesForExtrusion()
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("extrusion-box.gml", TestData.CityModel(
            TestData.Building("extrusion-box", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        BuildingPart part = ReadPart(path);
        var building = Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, building, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, building, rings));
        Assert.IsTrue(Stitching.TryStitchAll(mesh, out _));
        foreach (var block in mesh.Blocks)
            if (block.ComponentId < 0 && block.TriangleIndices.Count > 0)
                block.ComponentId = 0;

        var (groundLinks, eavesLinks) = WallGroundLinking.LinkWalls(mesh, in Precision);
        Assert.IsTrue(groundLinks > 0, "At least one wall should share a fixed edge with ground.");
        Assert.IsTrue(eavesLinks > 0, "Closed box: walls should share a horizontal edge with roof (eaves).");
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType != SurfaceType.Wall || !block.HasExtrusionGroundEdge)
                continue;
            Assert.IsTrue(
                WallGroundLinking.TryGetExtrusionPlane(mesh,
                    block.ExtrusionGroundVertexA, block.ExtrusionGroundVertexB,
                    out var n, out _),
                "Extrusion plane from ground edge");
            Assert.AreEqual(0.0, n[2], 1e-9, "Extrusion plane must be vertical");
        }
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType != SurfaceType.Wall || !block.HasEavesRoofEdge)
                continue;
            Assert.IsTrue(
                WallGroundLinking.TryGetEavesHorizontalPlane(mesh,
                    block.EavesRoofVertexA, block.EavesRoofVertexB,
                    out var n, out _),
                "Eaves horizontal plane");
            Assert.AreEqual(0.0, n[0], 1e-9);
            Assert.AreEqual(0.0, n[1], 1e-9);
            Assert.AreEqual(1.0, Math.Abs(n[2]), 1e-9);
        }

        Assert.IsTrue(CoordinateRepair.TryRecalculateMultiPlanePoints(in Precision, mesh));
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType is SurfaceType.Wall or SurfaceType.Ground)
            {
                Assert.IsFalse(block.PlaneConstraintRelaxed);
                Assert.IsFalse(block.ExportAsTriangles);
            }
        }
    }

    [TestMethod]
    public void GableWallRoofEdgesAreNotLinkedAsHorizontalEaves()
    {
        // Satteldach: Wall/Roof-Kante am Giebel ist schraeg — darf nicht als Traufe gelten.
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("gable-eaves.gml", TestData.CityModel(
            TestData.Building("gable-eaves", TestData.BuildingPart(
                TestData.ClosedGableWithTwoRoofPlanesGeometry(), "part"), "1000")));
        BuildingPart part = ReadPart(path);
        var building = Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, building, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, building, rings));
        Assert.IsTrue(Stitching.TryStitchAll(mesh, out _));
        foreach (var block in mesh.Blocks)
            if (block.ComponentId < 0 && block.TriangleIndices.Count > 0)
                block.ComponentId = 0;

        WallGroundLinking.LinkWalls(mesh, in Precision);
        // West/East gable walls should not get eaves from sloping ridge edges; south/north may have
        // horizontal eaves at z=5 with roof. At least ground extrusion should exist.
        int groundLinks = mesh.Blocks.Count(static b =>
            b.SurfaceType == SurfaceType.Wall && b.HasExtrusionGroundEdge);
        Assert.IsTrue(groundLinks > 0);
        // Any eaves link must be horizontal (Δz small) — enforced by linker; just ensure no crash.
        foreach (var block in mesh.Blocks)
        {
            if (!block.HasEavesRoofEdge)
                continue;
            var pa = mesh.GetSearchPoint(block.EavesRoofVertexA);
            var pb = mesh.GetSearchPoint(block.EavesRoofVertexB);
            Assert.IsTrue(Math.Abs(pa[2] - pb[2]) <= Math.Max(Precision.PlaneThreshold, 2 * Precision.DecimalsThreshold));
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

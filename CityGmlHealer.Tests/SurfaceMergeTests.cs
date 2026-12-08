using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlGeometry.Planes;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;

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
        Assert.AreEqual(GeometryType.Polygon, south.Geometries[0].GeometryType);
        Assert.IsTrue(healed.HasValidLayout());
    }

    [TestMethod]
    public void DoesNotMergeNonCoplanarRoofPlanesThatShareARidge()
    {
        // DESNALK0pF001iSj-Muster: Outlier-Budget allein würde mergen; die gemeinsame Firstnaht
        // liegt dann nicht auf der Joint-Ebene (PlaneThreshold) → Merge abgelehnt.
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("gable-roofs.gml", TestData.CityModel(
            TestData.Building("gable-roofs", TestData.BuildingPart(
                TestData.ClosedGableWithTwoRoofPlanesGeometry(), "part"), "1000")));
        BuildingPart original = ReadPart(path);
        Assert.AreEqual(2, original.Surfaces.Count(static s => s.SurfaceType == SurfaceType.Roof));

        HealingResult result = Healer.Heal(in Precision, Building.FromSingleBuildingPart(original));

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        var roofs = result.BuildingParts[0].Surfaces
            .Where(static s => s.SurfaceType == SurfaceType.Roof).ToArray();
        Assert.HasCount(2, roofs);
        Assert.IsTrue(roofs.Any(static s => s.GmlId == "roof-south"));
        Assert.IsTrue(roofs.Any(static s => s.GmlId == "roof-north"));
        Assert.IsTrue(roofs.All(static s => s.Geometries[0].GeometryType == GeometryType.Polygon));
    }

    [TestMethod]
    public void TryGroupedStillAllowsOutliersOnLargerCoplanarGroups()
    {
        // Outlier-Budget bleibt: 1 von 4 Punkten darf aus der Ebene fallen (floor(4/3)=1).
        Vector256<double>[] quadWithOneOutlier =
        [
            Vector256.Create(0.0, 0.0, 0.0, 0.0),
            Vector256.Create(1.0, 0.0, 0.0, 0.0),
            Vector256.Create(1.0, 1.0, 0.0, 0.0),
            Vector256.Create(0.0, 1.0, 1.0, 0.0),
        ];
        Assert.IsTrue(
            PlaneFit.TryGrouped(in Precision, quadWithOneOutlier, [0, 4], PlaneKind.General, out _));
    }

    [TestMethod]
    public void ISjRidgeJointPlaneLeavesSharedSeamOutsidePlaneThreshold()
    {
        // Face_000434X_0_3 / _0_8: TryGrouped akzeptiert mit Outlier-Budget, die First-Nahtpunkte
        // liegen aber ~4 m neben der Kompromiss-Trauf-Ebene → Naht-Regel greift.
        Vector256<double>[] face3 =
        [
            Vector256.Create(416591.442, 5657365.731, 180.040, 0.0),
            Vector256.Create(416595.894, 5657361.713, 180.040, 0.0), // First-Naht
            Vector256.Create(416600.959, 5657363.119, 176.041, 0.0), // First-Naht
            Vector256.Create(416597.081, 5657366.619, 176.040, 0.0),
            Vector256.Create(416594.899, 5657368.589, 176.040, 0.0),
            Vector256.Create(416592.323, 5657370.913, 176.040, 0.0),
        ];
        Vector256<double>[] face8 =
        [
            Vector256.Create(416595.013, 5657356.531, 176.040, 0.0),
            Vector256.Create(416595.379, 5657356.936, 176.040, 0.0),
            Vector256.Create(416598.183, 5657360.044, 176.041, 0.0),
            Vector256.Create(416600.959, 5657363.119, 176.041, 0.0), // First-Naht
            Vector256.Create(416595.894, 5657361.713, 180.040, 0.0), // First-Naht
        ];
        var all = face3.Concat(face8).ToArray();
        var anchor = (all.Aggregate(Vector256.Min) + all.Aggregate(Vector256.Max)) * 0.5;
        var r3 = face3.Select(p => p - anchor).ToArray();
        var r8 = face8.Select(p => p - anchor).ToArray();
        var points = r3.Concat(r8).ToArray();
        Assert.IsTrue(PlaneFit.TryGrouped(in Precision, points, [0, r3.Length, points.Length],
            PlaneKind.General, out var joint));

        // First-Endpunkte (relativ zum Anchor) — Abstand zur Joint-Ebene >> PlaneThreshold.
        var ridgeA = r3[1];
        var ridgeB = r3[2];
        double dA = Math.Abs(joint.DistanceToPoint(ridgeA));
        double dB = Math.Abs(joint.DistanceToPoint(ridgeB));
        Assert.IsTrue(dA > Precision.PlaneThreshold || dB > Precision.PlaneThreshold,
            $"Expected ridge off joint plane; dA={dA}, dB={dB}, thr={Precision.PlaneThreshold}");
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

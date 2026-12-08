using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class HealingResultTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void EmptyValidInputReportsStructuredInitialGeometryFailure()
    {
        var part = EmptyPart();
        var building = Building.FromSingleBuildingPart(part);

        HealingResult result = Healer.Heal(in Precision, building);

        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(HealingStatus.Failed, result.Status);
        Assert.AreEqual(HealingPhase.InitialGeometry, result.FailedPhase);
        Assert.HasCount(1, result.BuildingParts);
        Assert.AreSame(part, result.BuildingParts[0]);
        Assert.HasCount(1, result.Issues);
        Assert.AreEqual(QualityCodes.HealingFailed, result.Issues[0].Code);
        Assert.AreEqual("InitialGeometry", Parameter(result.Issues[0], "phase"));
        Assert.AreEqual("initial-geometry-failed", Parameter(result.Issues[0], "reason"));
        StringAssert.Contains(result.ToLogString(),
            "GE_BP_HEALING_FAILED [Error, Healing, Building:building-1");
        StringAssert.Contains(result.ToLogString(), "phase=InitialGeometry");
    }

    [TestMethod]
    public void InvalidLayoutIsDistinguishedFromPipelineFailure()
    {
        var part = EmptyPart() with { GeometryPosListIndices = [] };
        var building = Building.FromSingleBuildingPart(part);

        HealingResult result = Healer.Heal(in Precision, building);

        Assert.AreEqual(HealingStatus.InvalidInput, result.Status);
        Assert.IsNull(result.FailedPhase);
        Assert.AreEqual("input-layout-invalid", Parameter(result.Issues[0], "reason"));
        Assert.IsFalse(result.Issues[0].Parameters.Any(static value => value.Name == "phase"));
    }

    [TestMethod]
    public void QualityLogContainsIssueTargetParametersAndRepairAction()
    {
        var target = new GeometryTarget(GeometryTargetKind.Surface, "roof-1", 2, 3);
        var quality = new QualityResult(ValidationStatus.Invalid,
            [new QualityIssue("TEST_ERROR", QualitySeverity.Error, QualityStage.Healing,
                target, [new("reason", "constraint-failed")])],
            [new RepairAction("TEST_REPAIR", RepairOutcome.Applied, QualityStage.Export,
                target, ["TEST_ERROR"], [new("triangles", "4")])]);

        string log = quality.ToLogString();

        StringAssert.Contains(log,
            "TEST_ERROR [Error, Healing, Surface:roof-1,surface=2,geometry=3; reason=constraint-failed]");
        StringAssert.Contains(log,
            "TEST_REPAIR [Applied, Export, Surface:roof-1,surface=2,geometry=3; resolves=TEST_ERROR, triangles=4]");
    }

    private static BuildingPart EmptyPart()
        => new("building-1", "part-1", [], QualityResult.Valid,
            Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero,
            Array.Empty<Vector256<double>>(), [0], [0], [0], []);

    private static string Parameter(QualityIssue issue, string name)
        => issue.Parameters.Single(value => value.Name == name).Value;
}

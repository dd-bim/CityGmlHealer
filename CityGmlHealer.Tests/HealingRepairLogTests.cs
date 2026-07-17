using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

/// <summary>
/// Regressionstests für die Heilungsdokumentation auf dem ERFOLGSPFAD (Quality ADE Stufe B, siehe
/// CLAUDE.md „Fehler- und Qualitätsmodell"): surface-identitätsrelevante Reparaturen landen als
/// einzelne <c>RepairAction</c>s an der betroffenen Ausgabe-Surface, Massenoperationen als
/// aggregierte Zähler in <see cref="HealingResult.BuildingRepairs"/>. Eine bereits saubere Eingabe
/// darf umgekehrt KEINE Reparaturen melden -- die Dokumentation soll ausschließlich tatsächlich
/// ausgeführte Heilungen enthalten, kein Grundrauschen.
/// </summary>
[TestClass]
public sealed class HealingRepairLogTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    private const string CleanCubeBody = "";

    [TestMethod]
    public void CleanCubeReportsNoRepairs()
    {
        // Exakter, geschlossener Wuerfel auf dem Raster: nichts zu heilen -> keine RepairActions,
        // weder Building-weit noch an irgendeiner Surface.
        HealingResult result = HealSinglePart(CubeBody(shiftedSouthCorner: null));

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        Assert.HasCount(0, result.BuildingRepairs);
        foreach (var part in result.BuildingParts)
            foreach (var surface in part.Surfaces)
                Assert.HasCount(0, surface.Quality.Repairs,
                    $"Surface {surface.GmlId} sollte keine Reparaturen dokumentieren.");
    }

    [TestMethod]
    public void SplitWallMergeIsDocumentedOnSurvivorAndAsBuildingAggregates()
    {
        // Geteilte Suedwand (south-left + south-right, TestData-Fixture): der Merge muss an der
        // ueberlebenden Surface dokumentiert sein (RE_S_MERGED mit dem Namen der aufgegangenen
        // Flaeche), die Naht-Bereinigung Building-weit aggregiert (Boundary-Alignment fuegt die
        // Seam-Vertices in Ground/Roof ein, CollinearCleanup entfernt sie nach dem Merge wieder).
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("merge-log.gml", TestData.CityModel(
            TestData.Building("merge-log", TestData.BuildingPart(
                TestData.ClosedBoxWithSplitAttributedSouthWallGeometry(), "box-part"), "1000")));
        Building building = ReadBuilding(path);

        HealingResult result = Healer.Heal(in Precision, building);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        var south = result.BuildingParts[0].Surfaces.Single(
            static surface => surface.GmlId == "south-left");
        var merged = south.Quality.Repairs.Single(
            static repair => repair.Code == QualityCodes.SurfaceMergedNeighbors);
        StringAssert.Contains(merged.ToLogString(), "absorbed=south-right");

        var codes = result.BuildingRepairs.Select(static repair => repair.Code).ToArray();
        CollectionAssert.Contains(codes, QualityCodes.BuildingBoundaryAligned);
    }

    [TestMethod]
    public void CollinearEdgeVertexRemovalIsDocumentedAsBuildingAggregate()
    {
        // Das Kollinear-Fixture (Sued- und Westwand teilen sich einen entbehrlichen Zwischenvertex
        // auf ihrer gemeinsamen Solidkante): CollinearCleanup entfernt ihn, die Dokumentation muss
        // das Building-weit aggregiert melden.
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("collinear-log.gml", TestData.CityModel(
            TestData.Building("collinear-log", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        Building building = ReadBuilding(path);

        HealingResult result = Healer.Heal(in Precision, building);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        var simplified = result.BuildingRepairs.Single(
            static repair => repair.Code == QualityCodes.BuildingEdgesSimplified);
        StringAssert.Contains(simplified.ToLogString(), "vertices=");
    }

    [TestMethod]
    public void NearDuplicatePointsAreDocumentedAsClosedGap()
    {
        // Eine Wuerfelecke ist in der Suedwand um 0,01 m versetzt digitalisiert (innerhalb des
        // PointThresholds 0,05): die globale Dedup verschmilzt beide Punkte zu einem Vertex -- eine
        // ECHTE Lueckenschliessung, die (anders als bitidentische Ring-Eckduplikate) dokumentiert
        // werden muss.
        HealingResult result = HealSinglePart(CubeBody(shiftedSouthCorner: "0.01 0 0"));

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        var deduplicated = result.BuildingRepairs.Single(
            static repair => repair.Code == QualityCodes.BuildingPointsDeduplicated);
        string logText = deduplicated.ToLogString();
        StringAssert.Contains(logText, "gapVertices=1");
        StringAssert.Contains(logText, "maxDistance=0.01");
    }

    private static HealingResult HealSinglePart(string body)
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("repair-log.gml", TestData.CityModel(
            TestData.Building("repair-log", TestData.BuildingPart(body, "part"), "1000")));
        return Healer.Heal(in Precision, ReadBuilding(path));
    }

    private static Building ReadBuilding(string path)
    {
        Assert.IsTrue(ReadCityGml.TryOpenCityGmlFile(
            in Precision, path, [], out var reader, out _));
        using (reader)
        {
            Assert.IsTrue(reader.TryReadNext(out var building));
            Assert.IsFalse(reader.TryReadNext(out _));
            Assert.IsTrue(reader.Succeeded, reader.Result.Log);
            return building;
        }
    }

    /// <summary>Geschlossener 10er-Wuerfel; optional wird die Ecke (0,0,0) NUR im Suedwand-Ring durch
    /// die uebergebene Koordinate ersetzt (Naehe-Duplikat fuer den Dedup-Test).</summary>
    private static string CubeBody(string? shiftedSouthCorner)
    {
        string corner = shiftedSouthCorner ?? "0 0 0";
        return string.Concat(
            TestData.Surface("GroundSurface", "ground", "0 0 0 0 10 0 10 10 0 10 0 0 0 0 0"),
            TestData.Surface("RoofSurface", "roof", "0 0 10 10 0 10 10 10 10 0 10 10 0 0 10"),
            TestData.Surface("WallSurface", "south", $"{corner} 10 0 0 10 0 10 0 0 10 {corner}"),
            TestData.Surface("WallSurface", "east", "10 0 0 10 10 0 10 10 10 10 0 10 10 0 0"),
            TestData.Surface("WallSurface", "north", "10 10 0 0 10 0 0 10 10 10 10 10 10 10 0"),
            TestData.Surface("WallSurface", "west", "0 10 0 0 0 0 0 0 10 0 10 10 0 10 0"));
    }
}

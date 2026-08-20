using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

/// <summary>
/// Regressionstests für die am 17.07.2026 eingeführte Building-weite Heilung (Commit
/// <c>757d209</c>) und den nachfolgenden Fix der Solid-Partitionierung (siehe die Typ-Doku von
/// <see cref="CityGmlHealer.Healing.Stitching"/>). Die Heilungseinheit ist das TOPOLOGISCHE Solid, nicht der ursprüngliche BuildingPart:
/// zwei benachbarte BuildingParts können sich zu einem verbundenen Netz aus mehreren, sich
/// berührenden Solids ergänzen (Party-Wall-Fall), und ein einzelner, fehlerhafter BuildingPart kann
/// umgekehrt schon für sich aus mehreren getrennten Solids bestehen. Beide Fälle waren zuvor
/// ununterscheidbar von einer echten Volumenüberlappung (<c>solid-components-overlap</c>) bzw. einer
/// unauflösbaren Randmehrdeutigkeit (<c>ambiguous-edge-owners</c>).
/// </summary>
[TestClass]
public sealed class MultiSolidBuildingTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void TwoBuildingPartsWithDuplicatedPartyWallHealToTwoSeparateTouchingSolids()
    {
        // Zwei BuildingParts, x in [0,10] und x in [10,20], je ein vollständiger 10x10x10-Würfel.
        // Beide modellieren die gemeinsame Trennwand bei x=10 als je EIGENE, vollständige Wandkopie
        // (identische 3D-Koordinaten -- nach der building-weiten Dedup identische Vertex-IDs). Das
        // ist der reale LOD2-Modellierungsstil, der die DDn-Regression (solid-components-overlap
        // 42->817, ambiguous-edge-owners 118->426) ausgelöst hat.
        const string sharedWall = "10 0 0 10 10 0 10 10 10 10 0 10 10 0 0";
        string partA = TestData.BuildingPart(string.Concat(
            TestData.Surface("GroundSurface", "a-ground", "0 0 0 0 10 0 10 10 0 10 0 0 0 0 0"),
            TestData.Surface("RoofSurface", "a-roof", "0 0 10 10 0 10 10 10 10 0 10 10 0 0 10"),
            TestData.Surface("WallSurface", "a-south", "0 0 0 10 0 0 10 0 10 0 0 10 0 0 0"),
            TestData.Surface("WallSurface", "a-north", "10 10 0 0 10 0 0 10 10 10 10 10 10 10 0"),
            TestData.Surface("WallSurface", "a-west", "0 10 0 0 0 0 0 0 10 0 10 10 0 10 0"),
            TestData.Surface("WallSurface", "a-east-shared", sharedWall)), "part-a");
        string partB = TestData.BuildingPart(string.Concat(
            TestData.Surface("GroundSurface", "b-ground", "10 0 0 10 10 0 20 10 0 20 0 0 10 0 0"),
            TestData.Surface("RoofSurface", "b-roof", "10 0 10 20 0 10 20 10 10 10 10 10 10 0 10"),
            TestData.Surface("WallSurface", "b-south", "10 0 0 20 0 0 20 0 10 10 0 10 10 0 0"),
            TestData.Surface("WallSurface", "b-north", "20 10 0 10 10 0 10 10 10 20 10 10 20 10 0"),
            TestData.Surface("WallSurface", "b-east", "20 0 0 20 10 0 20 10 10 20 0 10 20 0 0"),
            // Identische Koordinaten wie a-east-shared -- dieselbe Wand, unabhängig modelliert.
            TestData.Surface("WallSurface", "b-west-shared", sharedWall)), "part-b");

        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("party-wall.gml", TestData.CityModel(
            TestData.Building("party-wall-building", string.Concat(partA, partB), "1000")));
        Building building = ReadBuilding(path);
        Assert.HasCount(2, building.BuildingParts);

        HealingResult result = Healer.Heal(in Precision, building);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        // Beide Würfel bleiben eigenständige, sich nur an der Trennwand berührende Solids -- keine
        // Verschmelzung (das ist ein separat zu entwerfendes künftiges Endziel).
        Assert.HasCount(2, result.BuildingParts);
        foreach (var part in result.BuildingParts)
        {
            Assert.IsTrue(part.IsValid);
            Assert.IsTrue(part.HasValidLayout());
        }
        // Nutzer-Vorgabe (GmlId-Schema, 17. Juli 2026): jeder Ausgabe-Teil entspricht hier 1:1 einem
        // unveränderten Original-BuildingPart (kein Merge, keine Aufspaltung) -- beide behalten daher
        // ihre ORIGINALE PartGmlId, obwohl das Building insgesamt mehrere Ausgabe-Teile hat.
        CollectionAssert.AreEquivalent(
            new[] { "part-a", "part-b" },
            result.BuildingParts.Select(static part => part.PartGmlId).ToArray());
        // Im DEBUG-Build prüft Healer.Heal bereits selbst alle Solid-Validierungsinvarianten
        // (water-tight, Orientierung, Planarität, keine Überlappung) vor der Rückgabe -- ein
        // erfolgreiches Ergebnis hier schließt insbesondere "solid-components-overlap" zwischen den
        // beiden Würfeln bereits aus.
    }

    [TestMethod]
    public void SingleErroneousBuildingPartWithTwoDisjointSolidsHealsBothIndependently()
    {
        // EIN BuildingPart, aber zwei räumlich getrennte, sich nirgends berührende Würfel (x in
        // [0,10] und x in [100,110]) -- ein fehlerhafter Eingabefall, der schon VOR der Building-
        // weiten Heilung möglich war ("Ein BuildingPart kann in mehrere, sich höchstens
        // an einzelnen Kanten berührende Solids zerfallen"). Die Heilungseinheit ist das
        // topologische Solid, nicht der BuildingPart -- dieser Fall muss weiterhin sauber in zwei
        // Solids getrennt werden, unabhängig vom Party-Wall-Fix oben.
        string body = string.Concat(
            TestData.Surface("GroundSurface", "a-ground", "0 0 0 0 10 0 10 10 0 10 0 0 0 0 0"),
            TestData.Surface("RoofSurface", "a-roof", "0 0 10 10 0 10 10 10 10 0 10 10 0 0 10"),
            TestData.Surface("WallSurface", "a-south", "0 0 0 10 0 0 10 0 10 0 0 10 0 0 0"),
            TestData.Surface("WallSurface", "a-east", "10 0 0 10 10 0 10 10 10 10 0 10 10 0 0"),
            TestData.Surface("WallSurface", "a-north", "10 10 0 0 10 0 0 10 10 10 10 10 10 10 0"),
            TestData.Surface("WallSurface", "a-west", "0 10 0 0 0 0 0 0 10 0 10 10 0 10 0"),
            TestData.Surface("GroundSurface", "b-ground",
                "100 0 0 100 10 0 110 10 0 110 0 0 100 0 0"),
            TestData.Surface("RoofSurface", "b-roof",
                "100 0 10 110 0 10 110 10 10 100 10 10 100 0 10"),
            TestData.Surface("WallSurface", "b-south",
                "100 0 0 110 0 0 110 0 10 100 0 10 100 0 0"),
            TestData.Surface("WallSurface", "b-east",
                "110 0 0 110 10 0 110 10 10 110 0 10 110 0 0"),
            TestData.Surface("WallSurface", "b-north",
                "110 10 0 100 10 0 100 10 10 110 10 10 110 10 0"),
            TestData.Surface("WallSurface", "b-west",
                "100 10 0 100 0 0 100 0 10 100 10 10 100 10 0"));

        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("two-solids-one-part.gml", TestData.CityModel(
            TestData.Building("two-solids-one-part-building",
                TestData.BuildingPart(body, "part-a"), "1000")));
        Building building = ReadBuilding(path);
        Assert.HasCount(1, building.BuildingParts);

        HealingResult result = Healer.Heal(in Precision, building);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        Assert.HasCount(2, result.BuildingParts);
        foreach (var part in result.BuildingParts)
        {
            Assert.IsTrue(part.IsValid);
            Assert.IsTrue(part.HasValidLayout());
        }
        // Nutzer-Vorgabe (GmlId-Schema, 17. Juli 2026): das einzige Original-BuildingPart ("part-a")
        // zerfällt hier in ZWEI Solids -- keines der beiden Ergebnisse beansprucht dessen Original-Id
        // mehr exklusiv, beide sind neu erzeugte Elemente und bekommen die eigene, von der Building-Id
        // abgeleitete Id "{BuildingGmlId}_{Index}_Part".
        CollectionAssert.AreEquivalent(
            new[] { "two-solids-one-part-building_0_Part", "two-solids-one-part-building_1_Part" },
            result.BuildingParts.Select(static part => part.PartGmlId).ToArray());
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
}

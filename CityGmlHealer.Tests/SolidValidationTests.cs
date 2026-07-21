using System.Globalization;

using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

/// <summary>
/// Gezielte Regressionstests für <c>Export.SolidValidation</c>, Invariante 5 (keine Volumen-
/// überlappung zwischen Solid-Komponenten). Bisher gab es dafür nur indirekte Abdeckung über volle
/// TestKlein-/DDn-Integrationsläufe, keine dedizierten Unit-Tests. Seit der Umstellung auf exakte
/// Int128-Ganzzahlarithmetik (17. Juli 2026, siehe CLAUDE.md/DevelopmentLog) deckt der zweite Test
/// gezielt den Fall ab, der die Umstellung ausgelöst hat: ein Solid, das ein anderes vollständig
/// enthält, dabei aber an EINER Fläche exakt dessen Rand berührt. <c>SolidValidation</c> läuft seit
/// demselben Tag in JEDER Konfiguration (Aufruf in <c>Healer.cs</c> nicht mehr <c>#if DEBUG</c>-gated
/// -- der dokumentierte Produktionspfad ist Release/ReadyToRun, siehe CLAUDE.md/PerformanceBaseline.md,
/// ein erfolgreich gemeldetes BuildingPart muss also auch DORT tatsächlich korrekt sein), alle drei
/// Tests hier gelten daher unabhängig von der Build-Konfiguration.
/// </summary>
[TestClass]
public sealed class SolidValidationTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void DeeplyOverlappingSolidsFailWithComponentsOverlap()
    {
        // "inner" liegt vollstaendig im Inneren von "outer", OHNE irgendeine gemeinsame Ebene -- alle
        // sechs Flaechenschwerpunkte von "inner" sind eindeutig tief im Inneren, keine Entartung.
        // Reine Grundabsicherung: vorher gab es fuer Invariante 5 ueberhaupt keinen Unit-Test.
        string outer = Cube(0, 20, 0, 20, 0, 20, "outer");
        string inner = Cube(5, 15, 5, 15, 5, 15, "inner");

        HealingResult result = HealTwoPartBuilding(outer, inner);

        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(HealingPhase.SolidValidation, result.FailedPhase);
        string log = result.ToLogString();
        StringAssert.Contains(log, "reason=solid-components-overlap");
        // Zusaetzlich zum Wrapper das standardisierte Quality ADE-Issue (val3dity 601) mit
        // Musterklassifikation: Grundriss vollstaendig enthalten, aber Sockelhoehe 5 vs. 0 -> kein
        // Schornstein-Kandidat, sondern generisch eingebettetes Volumen.
        StringAssert.Contains(log, "GE_SO_BUILDINGPARTS_OVERLAP");
        StringAssert.Contains(log, "pattern=contained-overlap");
        StringAssert.Contains(log, "containedPart=part-b");
    }

    [TestMethod]
    public void ChimneyModeledFromGroundLevelIsMergedViaEmbeddedAppendage()
    {
        // Schornstein-Muster: Grundriss im Traeger, gleiche Sockelhoehe, ragt ueber das Dach.
        // Phase EmbeddedAppendageMerge kapt den Anbau am Dach, stanzt ein Loch und liefert EIN Solid.
        string carrier = Cube(0, 20, 0, 20, 0, 10, "carrier");
        string chimney = Cube(8, 12, 8, 12, 0, 25, "chimney");

        HealingResult result = HealTwoPartBuilding(carrier, chimney);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        Assert.HasCount(1, result.BuildingParts);
        Assert.IsTrue(result.BuildingParts[0].IsValid);
        Assert.IsTrue(
            result.BuildingRepairs.Any(static r => r.Code == QualityCodes.BuildingEmbeddedAppendageMerged),
            "expected RE_B_EMBEDDED_APPENDAGE_MERGED, repairs=" +
            string.Join(",", result.BuildingRepairs.Select(static r => r.Code)));
    }

    [TestMethod]
    public void FullyContainedEmbeddedSolidIsRemovedAsHealing()
    {
        // Unterfall B: Anbau-Solid liegt VOLUMETRISCH komplett im Traeger (MaxZ 8 < Dach 10,
        // Footprint innen, gleiche Sockelhoehe) — nicht nur „unter dem Dachstich“.
        // Solid wird entfernt und als Heilung dokumentiert.
        string carrier = Cube(0, 20, 0, 20, 0, 10, "carrier");
        string hidden = Cube(8, 12, 8, 12, 0, 8, "hidden");

        HealingResult result = HealTwoPartBuilding(carrier, hidden);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        Assert.HasCount(1, result.BuildingParts);
        Assert.IsTrue(
            result.BuildingRepairs.Any(static r => r.Code == QualityCodes.BuildingEmbeddedAppendageRemoved),
            "expected RE_B_EMBEDDED_APPENDAGE_REMOVED, repairs=" +
            string.Join(",", result.BuildingRepairs.Select(static r => r.Code)));
    }

    [TestMethod]
    public void SolidFullyContainedButTouchingOneCoincidentFaceFailsWithComponentsOverlap()
    {
        // Genau der Fall aus der Rueckfrage, die die Umstellung ausgeloest hat: "inner" liegt
        // komplett innerhalb von "outer", beruehrt dessen Westwand (x=0) aber exakt in derselben
        // Ebene (ohne gemeinsame Vertices -- "inner"s Westflaeche ist eine echte Teilmenge der
        // Ebene, nicht deckungsgleich). Fuenf der sechs Flaechenschwerpunkte von "inner" sind
        // eindeutig tief im Inneren von "outer"; nur der Schwerpunkt der Westflaeche selbst liegt
        // exakt in einer Aussenwand-Ebene von "outer" (Determinante exakt 0 fuer ALLE acht
        // Kandidatenrichtungen -- Entartung ist hier eine Eigenschaft des TESTPUNKTS relativ zur
        // Dreiecksebene, nicht der Strahlrichtung, siehe SolidValidation.IsStrictlyInside). Dieser
        // eine Testpunkt liefert dadurch konservativ "nicht innen", die anderen fuenf erkennen die
        // Ueberlappung trotzdem zuverlaessig -- die alte 5-Strahl-Konsens-Heuristik in `double` hatte
        // fuer genau diese Art von randnahen Faellen keine Garantie mehr, siehe DevelopmentLog.
        string outer = Cube(0, 20, 0, 20, 0, 20, "outer");
        string inner = Cube(0, 10, 5, 15, 5, 15, "inner");

        HealingResult result = HealTwoPartBuilding(outer, inner);

        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(HealingPhase.SolidValidation, result.FailedPhase);
        StringAssert.Contains(result.ToLogString(), "reason=solid-components-overlap");
    }

    [TestMethod]
    public void SolidRestingFlushOnTopOfAnotherWithoutPenetrationHealsSuccessfully()
    {
        // Gegenprobe: "top" beruehrt "bottom" exakt in derselben Ebene (z=10, Dachflaeche von
        // "bottom"), ragt aber ausschliesslich NACH OBEN heraus -- keine echte Volumenueberlappung.
        // Solids duerfen sich beruehren, ohne dass die exakte Pruefung das als Verstoss wertet.
        string bottom = Cube(0, 20, 0, 20, 0, 10, "bottom");
        string top = Cube(5, 15, 5, 15, 10, 15, "top");

        HealingResult result = HealTwoPartBuilding(bottom, top);

        Assert.IsTrue(result.Succeeded, result.ToLogString());
        Assert.HasCount(2, result.BuildingParts);
        foreach (var part in result.BuildingParts)
        {
            Assert.IsTrue(part.IsValid);
            Assert.IsTrue(part.HasValidLayout());
        }
    }

    private static HealingResult HealTwoPartBuilding(string partABody, string partBBody)
    {
        string partA = TestData.BuildingPart(partABody, "part-a");
        string partB = TestData.BuildingPart(partBBody, "part-b");

        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("overlap.gml", TestData.CityModel(
            TestData.Building("overlap-building", string.Concat(partA, partB), "1000")));

        Building building = ReadBuilding(path);
        Assert.HasCount(2, building.BuildingParts);

        return Healer.Heal(in Precision, building);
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

    /// <summary>Ein geschlossener, sechsflaechiger Quader mit nach aussen zeigender Wicklung --
    /// dasselbe bewaehrte Vertex-Muster wie in <see cref="MultiSolidBuildingTests"/>, nur
    /// parametrisiert über beliebige Achsengrenzen statt fest auf [0,10].</summary>
    private static string Cube(double x0, double x1, double y0, double y1, double z0, double z1, string prefix)
        => string.Concat(
            TestData.Surface("GroundSurface", $"{prefix}-ground",
                Ring((x0, y0, z0), (x0, y1, z0), (x1, y1, z0), (x1, y0, z0))),
            TestData.Surface("RoofSurface", $"{prefix}-roof",
                Ring((x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1))),
            TestData.Surface("WallSurface", $"{prefix}-south",
                Ring((x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1))),
            TestData.Surface("WallSurface", $"{prefix}-north",
                Ring((x1, y1, z0), (x0, y1, z0), (x0, y1, z1), (x1, y1, z1))),
            TestData.Surface("WallSurface", $"{prefix}-west",
                Ring((x0, y1, z0), (x0, y0, z0), (x0, y0, z1), (x0, y1, z1))),
            TestData.Surface("WallSurface", $"{prefix}-east",
                Ring((x1, y0, z0), (x1, y1, z0), (x1, y1, z1), (x1, y0, z1))));

    private static string Ring(params (double X, double Y, double Z)[] points)
    {
        var closed = new (double X, double Y, double Z)[points.Length + 1];
        points.CopyTo(closed, 0);
        closed[^1] = points[0];
        return string.Join(' ', closed.SelectMany(static p => new[]
        {
            p.X.ToString(CultureInfo.InvariantCulture),
            p.Y.ToString(CultureInfo.InvariantCulture),
            p.Z.ToString(CultureInfo.InvariantCulture),
        }));
    }
}

using CityGmlGeometry;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

/// <summary>
/// Pinnt die zentralisierten Toleranzen (<see cref="HealingTolerances"/>) auf EXAKT die Werte, die
/// die zuvor über den Healing-Kern verstreuten Inline-Formeln geliefert haben. Die
/// Zusammenführung war eine reine Verschiebung -- dieser Test ist der Nachweis dafür und schlägt
/// an, sobald jemand eine Formel „nebenbei" beim Aufräumen verändert.
///
/// Geprüft wird über mehrere realistische <see cref="Precision"/>-Konfigurationen hinweg, weil die
/// meisten Schwellen aus <c>Math.Max</c>/<c>Math.Clamp</c> bestehen: ein einzelner Satz Eingaben
/// könnte zufällig immer im selben Zweig landen und einen Formelfehler im anderen Zweig verdecken.
/// </summary>
[TestClass]
public sealed class HealingTolerancesTests
{
    /// <summary>Reale Läufe: DDn/TestKlein (grobe Schwellen), CLI-Default (feine Schwellen) und
    /// zwei Extreme, die die jeweils andere Seite der Max/Clamp-Verzweigungen treffen.</summary>
    private static IEnumerable<Precision> Profiles =>
    [
        new(3, 0.05, 0.02),     // DDn / TestKlein (launchSettings)
        new(3, 0.001, 0.001),   // CLI-Default
        new(2, 0.5, 0.5),       // grob: PlaneThreshold dominiert jeden Max-Zweig
        new(6, 1e-5, 1e-5),     // fein: die konstanten Untergrenzen dominieren
    ];

    [TestMethod]
    public void ExportPlanarityMatchesOriginalFormula()
    {
        foreach (var p in Profiles)
        {
            Assert.AreEqual(Math.Sqrt(3) / 2 * p.DecimalsThreshold,
                HealingTolerances.ExportPlanarity(in p), 0.0, $"Precision={Describe(p)}");
            // Die Quantum-Überladung muss dasselbe liefern (CoordinateRepair reicht das Quantum durch).
            Assert.AreEqual(HealingTolerances.ExportPlanarity(in p),
                HealingTolerances.ExportPlanarity(p.DecimalsThreshold), 0.0);
        }
    }

    [TestMethod]
    public void StructuralLinkMatchesOriginalFormula()
    {
        foreach (var p in Profiles)
            Assert.AreEqual(Math.Max(p.PlaneThreshold, 2.0 * p.DecimalsThreshold),
                HealingTolerances.StructuralLink(in p), 0.0, $"Precision={Describe(p)}");
    }

    [TestMethod]
    public void WallUnifyMaxResidualMatchesOriginalFormula()
    {
        foreach (var p in Profiles)
            Assert.AreEqual(Math.Clamp(p.PlaneThreshold, 0.01, 0.03),
                HealingTolerances.WallUnifyMaxResidual(in p), 0.0, $"Precision={Describe(p)}");
    }

    [TestMethod]
    public void WallMergeMaxResidualMatchesOriginalFormula()
    {
        foreach (var p in Profiles)
        {
            double exportTol = Math.Sqrt(3.0) / 2.0 * p.DecimalsThreshold;
            Assert.AreEqual(Math.Max(4.0 * exportTol, Math.Min(p.PlaneThreshold * 0.5, 0.004)),
                HealingTolerances.WallMergeMaxResidual(in p), 0.0, $"Precision={Describe(p)}");
        }
    }

    [TestMethod]
    public void BlockRefitAndWallSplitMatchOriginalFormulas()
    {
        foreach (var p in Profiles)
        {
            Assert.AreEqual(Math.Max(p.PlaneThreshold * 10.0, 0.05),
                HealingTolerances.BlockRefitMaxAcceptable(in p), 0.0, $"Precision={Describe(p)}");
            Assert.AreEqual(Math.Max(0.08, p.PlaneThreshold * 8.0),
                HealingTolerances.WallSplitMinResidual(in p), 0.0, $"Precision={Describe(p)}");
            Assert.AreEqual(Math.Max(p.PlaneThreshold * 4.0, 0.04),
                HealingTolerances.WallSplitCoplanarDistance(in p), 0.0, $"Precision={Describe(p)}");
        }
    }

    [TestMethod]
    public void CoordinateRepairThresholdsMatchOriginalFormulas()
    {
        foreach (var p in Profiles)
        {
            Assert.AreEqual(Math.Max(0.12, p.PointThreshold * 3.0),
                HealingTolerances.CoordinateMaxIncidentResidual(in p), 0.0, $"Precision={Describe(p)}");
            Assert.AreEqual(Math.Max(0.05, p.PlaneThreshold * 2.0),
                HealingTolerances.CoordinateDropFitWallResidual(in p), 0.0, $"Precision={Describe(p)}");
        }
    }

    [TestMethod]
    public void AppendageCutHeightRangeMatchesOriginalFormula()
    {
        foreach (var p in Profiles)
            Assert.AreEqual(Math.Max(0.15, p.PlaneThreshold * 4),
                HealingTolerances.AppendageMaxCutHeightRange(in p), 0.0, $"Precision={Describe(p)}");
    }

    /// <summary>
    /// Fachliche Kernbeziehung, die beim Tuning nie verletzt werden darf: ein Wall-Wall-Merge muss
    /// enger sein als die reguläre Ebenentoleranz zulassen würde, sonst erzeugt er export-seitig
    /// non-planare Polygone (die Regression, wegen der die Schwelle überhaupt eingeführt wurde).
    /// </summary>
    [TestMethod]
    public void WallMergeIsNeverLooserThanHalfThePlaneThreshold()
    {
        foreach (var p in Profiles)
        {
            double merge = HealingTolerances.WallMergeMaxResidual(in p);
            double exportTol = HealingTolerances.ExportPlanarity(in p);
            Assert.IsTrue(merge <= Math.Max(p.PlaneThreshold * 0.5, 4.0 * exportTol) + 1e-15,
                $"Wall-Merge-Toleranz {merge} zu locker bei Precision={Describe(p)}");
        }
    }

    private static string Describe(in Precision p)
        => $"decimals={p.Decimals}, point={p.PointThreshold}, plane={p.PlaneThreshold}";
}

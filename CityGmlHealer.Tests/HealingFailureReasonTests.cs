using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Text;

namespace CityGmlHealer.Tests;

/// <summary>
/// Sichert den Vertrag des geschlossenen Fehler-Vokabulars ab. Die Kebab-Case-Außendarstellung ist
/// ein Datenbank-/Auswertungsvertrag (SQLite-Parameter <c>reason</c>, Metrics-JSON, Baselines in
/// <c>tools/Test-CityGmlHealer.ps1</c>, Fehlerprofile in <c>doc/DevelopmentLog.md</c>) -- ein
/// unbemerkt geänderter oder vergessener Eintrag würde archivierte Läufe unvergleichbar machen.
/// </summary>
[TestClass]
public sealed class HealingFailureReasonTests
{
    private static IEnumerable<HealingFailureReason> AllReasons
        => Enum.GetValues<HealingFailureReason>();

    private static IEnumerable<HealingFailureReason> RealReasons
        => AllReasons.Where(static reason => reason != HealingFailureReason.None);

    [TestMethod]
    public void EveryReasonHasANonEmptyWireString()
    {
        // Ein neu hinzugefügter Enum-Wert ohne Eintrag in ToWireString wirft dort bewusst statt still
        // einen leeren/falschen Grund in die Datenbank zu schreiben.
        foreach (var reason in RealReasons)
            Assert.IsFalse(string.IsNullOrEmpty(reason.ToWireString()),
                $"{reason} hat keine Aussendarstellung.");

        Assert.AreEqual(string.Empty, HealingFailureReason.None.ToWireString());
    }

    [TestMethod]
    public void WireStringsAreUnique()
    {
        // Zwei Ursachen mit derselben Aussendarstellung waeren in der Datenbank nicht mehr
        // unterscheidbar -- genau die Verwechslungsgefahr, die das Enum beseitigen soll.
        var duplicates = RealReasons
            .GroupBy(static reason => reason.ToWireString())
            .Where(static group => group.Count() > 1)
            .Select(static group => $"{group.Key}: {string.Join(", ", group)}")
            .ToArray();

        Assert.IsEmpty(duplicates, $"Doppelte Aussendarstellungen: {string.Join(" | ", duplicates)}");
    }

    [TestMethod]
    public void WireStringMatchesKebabCaseOfEnumMemberName()
    {
        // Tippschutz fuer die bewusst HANDGEPFLEGTE switch-Abbildung (siehe deren Doku, warum sie
        // nicht automatisch abgeleitet wird): sie muss trotzdem exakt der PascalCase→kebab-case-Form
        // des Enum-Namens entsprechen, sonst ist ein Zeichendreher unbemerkt in die DB gelangt.
        foreach (var reason in RealReasons)
            Assert.AreEqual(ToKebabCase(reason.ToString()), reason.ToWireString(),
                $"Aussendarstellung von {reason} weicht vom Enum-Namen ab.");
    }

    [TestMethod]
    public void ComposedReasonAppendsInnerReason()
    {
        // aligned-boundary traegt immer einen inneren Grund (siehe FailureReason-Typ-Doku).
        var composed = new FailureReason(
            HealingFailureReason.AlignedBoundary, HealingFailureReason.RingTooSmall);

        Assert.AreEqual("aligned-boundary-ring-too-small", composed.ToWireString());
    }

    [TestMethod]
    public void PlainReasonHasNoInnerSuffix()
    {
        FailureReason plain = HealingFailureReason.OrientationConflict;

        Assert.AreEqual("orientation-conflict", plain.ToWireString());
        Assert.IsFalse(plain.IsNone);
    }

    private static string ToKebabCase(string pascalCase)
    {
        var builder = new StringBuilder(pascalCase.Length + 8);
        for (int i = 0; i < pascalCase.Length; i++)
        {
            char c = pascalCase[i];
            if (char.IsUpper(c))
            {
                if (i > 0) builder.Append('-');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }
}

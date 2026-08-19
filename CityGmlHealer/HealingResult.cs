using CityGmlElements.Elements;
using CityGmlElements.Quality;

namespace CityGmlHealer;

/// <summary>Grober, versionsneutraler Ausgang eines Healer-Durchlaufs. Die spätere Quality-ADE-
/// Abbildung kann auf den enthaltenen QualityIssues aufbauen, ohne die Geometriepipeline zu ändern.</summary>
public enum HealingStatus : byte
{
    Succeeded,
    InvalidInput,
    Failed,
}

/// <summary>
/// Strukturiertes Ergebnis statt eines informationsarmen bool-Werts. Bei Erfolg enthält
/// <see cref="BuildingParts"/> alle erzeugten Solids. Bei Misserfolg bleibt dort das unveränderte
/// Eingabe-BuildingPart erhalten; <see cref="FailedPhase"/> und <see cref="Issues"/> beschreiben den
/// Abbruch persistierbar und maschinenlesbar.
/// </summary>
public sealed record HealingResult(
    HealingStatus Status,
    HealingPhase? FailedPhase,
    BuildingPart[] BuildingParts,
    QualityIssue[] Issues)
{
    public bool Succeeded => Status == HealingStatus.Succeeded;

    /// <summary>
    /// Building-weit aggregierte Heilungsdokumentation (Quality ADE Stufe B): Reparaturen, die sich
    /// keinem einzelnen Ausgabe-Teil zuordnen lassen (Dedup, Boundary-Alignment, Lochschluss-Zähler,
    /// Kantenvereinfachung, Koordinatenkorrektur). Der Aufrufer (Program.cs) hängt sie vor dem
    /// Schreiben an die QualityResult des Buildings. Nur bei Erfolg gefüllt.
    /// </summary>
    public RepairAction[] BuildingRepairs { get; init; } = [];

    /// <summary>Der rohe <see cref="HealingLog"/> dieses (erfolgreichen) Durchlaufs -- dieselbe Quelle,
    /// aus der <see cref="BuildingRepairs"/> abgeleitet wurde. Nur bei Erfolg gesetzt; DEBUG-only
    /// konsumiert von <c>Program.cs</c> für die Batch-Zusammenfassung (<c>HealerDiagnostics</c>), damit
    /// dieselben Zahlen nicht zusätzlich einzeln in den Heilungsphasen mitgezählt werden müssen.</summary>
    public HealingLog? Log { get; init; }

    internal static HealingResult Success(BuildingPart[] parts, RepairAction[] buildingRepairs, HealingLog log)
        => new(HealingStatus.Succeeded, null, parts, []) { BuildingRepairs = buildingRepairs, Log = log };

    internal static HealingResult Failure(
        BuildingPart source,
        HealingStatus status,
        HealingPhase? phase,
        FailureReason reason,
        params QualityParameter[] details)
        => new(status, phase, [source],
            [BuildIssue(new GeometryTarget(GeometryTargetKind.BuildingPart,
                source.PartGmlId ?? source.BuildingGmlId), phase, reason, details)]);

    internal static HealingResult FailureAt(
        BuildingPart source,
        HealingStatus status,
        HealingPhase phase,
        FailureReason reason,
        GeometryTarget target,
        params QualityParameter[] details)
        => new(status, phase, [source], [BuildIssue(target, phase, reason, details)]);

    /// <summary>
    /// Building-weites Gegenstück zu <see cref="Failure"/>: <see cref="BuildingParts"/> trägt ALLE
    /// ursprünglichen Teile des Buildings (nicht nur eines), da eine Building-weite Heilung entweder
    /// ganz gelingt oder ganz scheitert -- passend zur ohnehin schon vor der Umstellung geltenden
    /// Alles-oder-nichts-Ausgabesemantik in <c>citygml2sqlite/Program.cs</c>.
    /// </summary>
    internal static HealingResult FailureForBuilding(
        Building building,
        HealingStatus status,
        HealingPhase? phase,
        FailureReason reason,
        params QualityParameter[] details)
        => new(status, phase, building.BuildingParts,
            [BuildIssue(new GeometryTarget(GeometryTargetKind.Building, building.GmlId), phase, reason, details)]);

    internal static HealingResult FailureForBuildingAt(
        Building building,
        HealingStatus status,
        HealingPhase phase,
        FailureReason reason,
        GeometryTarget target,
        params QualityParameter[] details)
        => new(status, phase, building.BuildingParts, [BuildIssue(target, phase, reason, details)]);

    /// <summary>Hängt zusätzliche, spezifischere Issues (z. B. standardisierte Quality ADE-Fehlercodes)
    /// hinter das generische Wrapper-Issue. Das Wrapper-Issue bleibt an erster Stelle -- Konsumenten,
    /// die den ersten "reason"-Parameter lesen (Metrics, Konsole), bleiben unbeeinflusst.</summary>
    internal HealingResult WithAdditionalIssues(params QualityIssue[] additionalIssues)
        => additionalIssues.Length == 0 ? this : this with { Issues = [.. Issues, .. additionalIssues] };

    private static QualityIssue BuildIssue(
        GeometryTarget target, HealingPhase? phase, FailureReason reason, QualityParameter[] details)
    {
        int fixedParameters = phase.HasValue ? 2 : 1;
        var parameters = new QualityParameter[fixedParameters + details.Length];
        int index = 0;
        if (phase.HasValue)
            parameters[index++] = new QualityParameter("phase", phase.Value.ToString());
        parameters[index++] = new QualityParameter("reason", reason.ToWireString());
        details.CopyTo(parameters, index);

        return new QualityIssue(QualityCodes.HealingFailed,
            QualitySeverity.Error, QualityStage.Healing, target, parameters);
    }

    public string ToLogString()
        => Issues.Length == 0 ? Status.ToString()
            : string.Join(" | ", Issues.Select(static issue => issue.ToLogString()));
}

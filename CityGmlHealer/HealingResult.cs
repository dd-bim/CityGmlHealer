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

    internal static HealingResult Success(BuildingPart[] parts)
        => new(HealingStatus.Succeeded, null, parts, []);

    internal static HealingResult Failure(
        BuildingPart source,
        HealingStatus status,
        HealingPhase? phase,
        string reason,
        params QualityParameter[] details)
        => CreateFailure(source, status, phase, reason,
            new GeometryTarget(GeometryTargetKind.BuildingPart,
                source.PartGmlId ?? source.BuildingGmlId), details);

    internal static HealingResult FailureAt(
        BuildingPart source,
        HealingStatus status,
        HealingPhase phase,
        string reason,
        GeometryTarget target,
        params QualityParameter[] details)
        => CreateFailure(source, status, phase, reason, target, details);

    private static HealingResult CreateFailure(
        BuildingPart source,
        HealingStatus status,
        HealingPhase? phase,
        string reason,
        GeometryTarget target,
        QualityParameter[] details)
    {
        int fixedParameters = phase.HasValue ? 2 : 1;
        var parameters = new QualityParameter[fixedParameters + details.Length];
        int index = 0;
        if (phase.HasValue)
            parameters[index++] = new QualityParameter("phase", phase.Value.ToString());
        parameters[index++] = new QualityParameter("reason", reason);
        details.CopyTo(parameters, index);

        var issue = new QualityIssue(QualityCodes.HealingFailed,
            QualitySeverity.Error, QualityStage.Healing,
            target, parameters);
        return new HealingResult(status, phase, [source], [issue]);
    }

    public string ToLogString()
        => Issues.Length == 0 ? Status.ToString()
            : string.Join(" | ", Issues.Select(static issue => issue.ToLogString()));
}

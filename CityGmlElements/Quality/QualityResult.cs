namespace CityGmlElements.Quality;

using System.Text;

public enum ValidationStatus : byte { NotValidated, Valid, Invalid, Failed }
public enum QualitySeverity : byte { Information, Warning, Error }
public enum QualityStage : byte { Import, Validation, Healing, Export }
public enum GeometryTargetKind : byte { CityModel, Building, BuildingPart, Surface, SurfaceGeometry, PosList, Point, Edge, Solid }
public enum RepairOutcome : byte { Applied, Skipped, Failed }

public sealed record QualityParameter(string Name, string Value);

public sealed record GeometryTarget(GeometryTargetKind Kind, string? GmlId = null,
    int SurfaceIndex = -1, int GeometryIndex = -1, int PosListIndex = -1, int ElementIndex = -1);

public sealed record QualityIssue(string Code, QualitySeverity Severity, QualityStage Stage,
    GeometryTarget Target, QualityParameter[] Parameters)
{
    /// <summary>Menschenlesbare, stabile Kurzform fuer Konsolenausgabe und die redundante Logspalte.
    /// Die strukturierten Spalten der QualityIssues-Tabelle bleiben die massgebliche Quelle.</summary>
    public string ToLogString()
    {
        var builder = new StringBuilder(Code.Length + 64);
        builder.Append(Code).Append(" [").Append(Severity).Append(", ").Append(Stage)
            .Append(", ").Append(Target.Kind);
        if (!string.IsNullOrEmpty(Target.GmlId))
            builder.Append(':').Append(Target.GmlId);
        AppendIndex(builder, "surface", Target.SurfaceIndex);
        AppendIndex(builder, "geometry", Target.GeometryIndex);
        AppendIndex(builder, "posList", Target.PosListIndex);
        AppendIndex(builder, "element", Target.ElementIndex);
        for (int i = 0; i < Parameters.Length; i++)
        {
            builder.Append(i == 0 ? "; " : ", ");
            builder.Append(Parameters[i].Name).Append('=').Append(Parameters[i].Value);
        }
        return builder.Append(']').ToString();

        static void AppendIndex(StringBuilder target, string name, int value)
        {
            if (value >= 0) target.Append(',').Append(name).Append('=').Append(value);
        }
    }
}

public sealed record RepairAction(string Code, RepairOutcome Outcome, QualityStage Stage,
    GeometryTarget Target, string[] ResolvedIssueCodes, QualityParameter[] Parameters)
{
    public string ToLogString()
    {
        var builder = new StringBuilder(Code.Length + 64);
        builder.Append(Code).Append(" [").Append(Outcome).Append(", ").Append(Stage)
            .Append(", ").Append(Target.Kind);
        if (!string.IsNullOrEmpty(Target.GmlId))
            builder.Append(':').Append(Target.GmlId);
        if (Target.SurfaceIndex >= 0) builder.Append(",surface=").Append(Target.SurfaceIndex);
        if (Target.GeometryIndex >= 0) builder.Append(",geometry=").Append(Target.GeometryIndex);
        if (Target.PosListIndex >= 0) builder.Append(",posList=").Append(Target.PosListIndex);
        if (Target.ElementIndex >= 0) builder.Append(",element=").Append(Target.ElementIndex);
        if (ResolvedIssueCodes.Length != 0)
            builder.Append("; resolves=").AppendJoin(',', ResolvedIssueCodes);
        for (int i = 0; i < Parameters.Length; i++)
        {
            builder.Append(ResolvedIssueCodes.Length == 0 && i == 0 ? "; " : ", ");
            builder.Append(Parameters[i].Name).Append('=').Append(Parameters[i].Value);
        }
        return builder.Append(']').ToString();
    }
}

/// <summary>Versionsneutrales Qualitätsresultat nach dem Grundmodell der CityGML Quality ADE.</summary>
public sealed record QualityResult(ValidationStatus Status, QualityIssue[] Issues, RepairAction[] Repairs)
{
    public static QualityResult Valid { get; } = new(ValidationStatus.Valid, [], []);
    public static QualityResult NotValidated { get; } = new(ValidationStatus.NotValidated, [], []);

    public bool IsValid => Status == ValidationStatus.Valid
        && !Issues.Any(static issue => issue.Severity == QualitySeverity.Error);

    public string ToLogString()
    {
        if (Issues.Length == 0 && Repairs.Length == 0)
            return Status is ValidationStatus.Valid or ValidationStatus.NotValidated
                ? string.Empty
                : Status.ToString();
        var entries = new string[Issues.Length + Repairs.Length];
        int index = 0;
        foreach (var issue in Issues) entries[index++] = issue.ToLogString();
        foreach (var repair in Repairs) entries[index++] = repair.ToLogString();
        return string.Join(" | ", entries);
    }
}

public static class QualityCodes
{
    public const string XmlInvalidPosList = "GE_XML_INVALID_POSLIST";
    public const string PosListTooFewPoints = "GE_PL_TOO_FEW_POINTS";
    public const string PosListNotClosed = "GE_PL_NOT_CLOSED";
    public const string PosListClosureAdjusted = "RE_PL_CLOSURE_ADJUSTED";
    public const string GeometryMissingExterior = "GE_G_MISSING_EXTERIOR_POSLIST";
    public const string GeometryInvalidPosList = "GE_G_INVALID_POSLIST";
    public const string SurfaceNoValidGeometry = "GE_S_NO_VALID_GEOMETRY";
    public const string SurfaceInvalidGeometry = "GE_S_INVALID_GEOMETRY";
    public const string SurfaceMultipleGeometriesIgnored = "GE_S_MULTIPLE_GEOMETRIES_IGNORED";
    public const string BuildingPartNoValidSurfaces = "GE_BP_NO_VALID_SURFACES";
    public const string BuildingPartMissingGround = "SE_BP_MISSING_GROUND_SURFACE";
    public const string BuildingPartMissingRoof = "SE_BP_MISSING_ROOF_SURFACE";
    public const string BuildingPartTooFewWalls = "SE_BP_TOO_FEW_WALL_SURFACES";
    public const string MissingGmlId = "SE_ATTRIBUTE_MISSING_GML_ID";
    public const string GeneratedGmlId = "RE_ATTRIBUTE_GENERATED_GML_ID";
    public const string HealingFailed = "GE_BP_HEALING_FAILED";
    public const string BuildingContainsInvalidParts = "GE_B_INVALID_BUILDING_PARTS";
    public const string SurfacesChanged = "RE_BP_SURFACES_CHANGED";
}

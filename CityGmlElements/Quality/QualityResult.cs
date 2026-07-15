namespace CityGmlElements.Quality;

public enum ValidationStatus : byte { NotValidated, Valid, Invalid, Failed }
public enum QualitySeverity : byte { Information, Warning, Error }
public enum QualityStage : byte { Import, Validation, Healing, Export }
public enum GeometryTargetKind : byte { CityModel, Building, BuildingPart, Surface, Polygon, LinearRing, Point, Edge, Solid }
public enum RepairOutcome : byte { Applied, Skipped, Failed }

public sealed record QualityParameter(string Name, string Value);

public sealed record GeometryTarget(GeometryTargetKind Kind, string? GmlId = null,
    int SurfaceIndex = -1, int PolygonIndex = -1, int RingIndex = -1, int ElementIndex = -1);

public sealed record QualityIssue(string Code, QualitySeverity Severity, QualityStage Stage,
    GeometryTarget Target, QualityParameter[] Parameters);

public sealed record RepairAction(string Code, RepairOutcome Outcome, QualityStage Stage,
    GeometryTarget Target, string[] ResolvedIssueCodes, QualityParameter[] Parameters);

/// <summary>Versionsneutrales Qualitätsresultat nach dem Grundmodell der CityGML Quality ADE.</summary>
public sealed record QualityResult(ValidationStatus Status, QualityIssue[] Issues, RepairAction[] Repairs)
{
    public static QualityResult Valid { get; } = new(ValidationStatus.Valid, [], []);
    public static QualityResult NotValidated { get; } = new(ValidationStatus.NotValidated, [], []);

    public bool IsValid => Status == ValidationStatus.Valid
        && !Issues.Any(static issue => issue.Severity == QualitySeverity.Error);

    public string ToLogString() => Issues.Length == 0 ? string.Empty
        : string.Join(", ", Issues.Select(static issue => issue.Code).Distinct(StringComparer.Ordinal));
}

public static class QualityCodes
{
    public const string XmlInvalidPosList = "GE_XML_INVALID_POSLIST";
    public const string RingTooFewPoints = "GE_R_TOO_FEW_POINTS";
    public const string RingNotClosed = "GE_R_NOT_CLOSED";
    public const string RingClosureAdjusted = "RE_R_CLOSURE_ADJUSTED";
    public const string PolygonMissingExterior = "GE_P_MISSING_EXTERIOR_RING";
    public const string PolygonInvalidRing = "GE_P_INVALID_RING";
    public const string SurfaceNoValidPolygons = "GE_S_NO_VALID_POLYGONS";
    public const string SurfaceInvalidPolygon = "GE_S_INVALID_POLYGON";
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

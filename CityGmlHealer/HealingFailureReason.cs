namespace CityGmlHealer;

/// <summary>
/// Geschlossenes Vokabular aller Abbruchgründe der Heilungspipeline. Ersetzt die zuvor über den
/// gesamten Healing-Kern verstreuten Kebab-Case-String-Literale (rund 50 Stück), die weder vom
/// Compiler geprüft noch zentral auffindbar waren: ein Tippfehler in einem <c>reason</c>-String oder
/// eine neue Ursache, die an einer Auswertungsstelle vergessen wurde, fiel bisher frühestens beim
/// Auswerten der Datenbank auf.
///
/// <b>Die Kebab-Case-Schreibweise bleibt die verbindliche AUSSENDARSTELLUNG</b> (SQLite-Parameter
/// <c>reason</c>, Metrics-JSON, Konsolenausgabe, Baselines in <c>tools/Test-CityGmlHealer.ps1</c>,
/// Fehlerprofile in <c>doc/DevelopmentLog.md</c>) und ist deshalb byte-identisch zu vorher --
/// <see cref="HealingFailureReasonExtensions.ToWireString"/> ist die EINZIGE Stelle, an der
/// Enum-Wert und Außendarstellung aufeinandertreffen. Intern wird ausschließlich der Enum-Wert
/// weitergereicht, sodass <c>switch</c>-Auswertungen (siehe <c>Healer.BuildStitchingFailure</c>)
/// vom Compiler auf Vollständigkeit geprüft werden können.
/// </summary>
public enum HealingFailureReason : byte
{
    /// <summary>Kein Fehler / nicht gesetzt -- Standardwert eines noch nicht befüllten Failure-Werttyps.</summary>
    None = 0,

    // ---- Eingangsprüfung (Healer.Heal, vor jeder Phase) ----
    InputQualityInvalid,
    InputLayoutInvalid,

    // ---- InitialGeometry ----
    InitialGeometryFailed,

    // ---- SurfaceIngest (je Fläche) ----
    TooFewRingPoints,
    TooFewUniqueVertices,
    GridUnavailable,
    GridCoordinateCollision,
    AllPointsCollinear,
    PointInsertionFailed,
    SegmentConstraintFailed,
    EmptyWindingSurface,
    UnconstrainedClassificationBoundary,
    BoundaryRingBuildFailed,

    // ---- Stitching ----
    FixedRingInvalid,
    BoundaryEdgeRepeated,
    AmbiguousEdgeOwners,
    SameBlockEdgeOwners,
    OrientationConflict,

    // ---- Boundary-Alignment / HoleClosing ----
    BoundaryWithoutSurface,
    BoundaryEdgeNotSplittable,
    AmbiguousBoundarySplit,
    /// <summary>Trägt IMMER einen inneren Grund (siehe <see cref="FailureReason.Inner"/>): die
    /// Außendarstellung ist <c>aligned-boundary-{innerer Grund}</c>, weil beim Neuaufbau einer
    /// randangeglichenen Fläche sowohl Ring-Aufbau- als auch Ingest-Fehler auftreten können und die
    /// Diagnose beides unterscheiden können muss.</summary>
    AlignedBoundary,
    AliasedBoundaryBuildFailed,
    AliasedBoundaryTriangulationFailed,
    UnsafeInsertedVertexAlias,
    DuplicateSplitPlan,
    RingTooSmall,
    SplitPlanNotConsumed,
    CanonicalRingTooSmall,
    ExistingGridCoordinateCollision,
    BoundaryAlignmentIterationLimit,
    HoleClosingFailed,
    OpenBoundariesRemain,

    // ---- CoplanarUnion (nur intern; kein Building-Abbruch, siehe CoplanarUnion-Typ-Doku) ----
    CoplanarUnionPlaneFitFailed,
    CoplanarUnionRingCollectFailed,
    CoplanarUnionIngestFailed,
    CoplanarUnionRestitchFailed,

    // ---- CollinearCleanup ----
    CollinearCleanupResidualBoundary,

    // ---- CoordinateRepair ----
    CoordinateRepairFailed,

    // ---- SurfaceExport ----
    MeshHasNoComponents,
    BlockHasNoBoundary,
    StructuralSurfaceMustRemainPolygon,
    RoundedTriangleCollapsed,
    BlockHasNoRealTriangles,
    RoundedRingAreaCollapsed,
    RoundedRingVertexCollision,
    InteriorRingWithoutExterior,
    SurfaceExportEmpty,
    SurfaceExportInvalid,

    // ---- SolidValidation (die fünf nicht verhandelbaren Invarianten) ----
    SolidNotWatertight,
    SolidOrientationConflict,
    SolidSurfaceNotPlanar,
    SolidComponentsOverlap,

    // ---- Auffangnetz ----
    UnexpectedException,
}

/// <summary>
/// Ein Abbruchgrund samt optionalem, GESCHACHTELTEM Grund. Nötig für die zusammengesetzte
/// Außendarstellung <c>aligned-boundary-{innerer Grund}</c> (siehe
/// <see cref="HealingFailureReason.AlignedBoundary"/>) -- ohne diese Struktur müsste dafür wieder
/// ein freier String durch die Pipeline laufen und das geschlossene Vokabular aufbrechen.
///
/// Die implizite Konvertierung aus <see cref="HealingFailureReason"/> hält alle übrigen
/// Aufrufstellen unverändert kurz: <c>Fail(..., HealingFailureReason.RingTooSmall)</c> genügt.
/// </summary>
public readonly record struct FailureReason(
    HealingFailureReason Value,
    HealingFailureReason Inner = HealingFailureReason.None)
{
    public static implicit operator FailureReason(HealingFailureReason value) => new(value);

    public bool IsNone => Value == HealingFailureReason.None;

    /// <summary>Die verbindliche Außendarstellung (SQLite/Metrics/Konsole), siehe
    /// <see cref="HealingFailureReason"/>-Typ-Doku.</summary>
    public string ToWireString()
        => Inner == HealingFailureReason.None
            ? Value.ToWireString()
            : $"{Value.ToWireString()}-{Inner.ToWireString()}";

    public override string ToString() => ToWireString();
}

public static class HealingFailureReasonExtensions
{
    /// <summary>
    /// Die EINZIGE Stelle, an der ein Enum-Wert auf seine persistierte Außendarstellung trifft.
    /// Bewusst ein expliziter <c>switch</c> statt einer automatischen PascalCase→kebab-case-Ableitung
    /// per Reflection: die Strings sind ein Datenbank-/Auswertungsvertrag, der beim Umbenennen eines
    /// Enum-Werts NICHT stillschweigend mitwandern darf, und ein Volltextsuchen nach einem in der
    /// Datenbank gefundenen Grund (z. B. <c>orientation-conflict</c>) muss hier landen. Ein neuer
    /// Enum-Wert ohne Eintrag löst die <c>ArgumentOutOfRangeException</c> unten aus und wird zusätzlich
    /// von <c>HealingFailureReasonTests</c> erkannt, bevor er je in eine Datenbank gelangt.
    /// </summary>
    public static string ToWireString(this HealingFailureReason reason) => reason switch
    {
        HealingFailureReason.None => string.Empty,

        HealingFailureReason.InputQualityInvalid => "input-quality-invalid",
        HealingFailureReason.InputLayoutInvalid => "input-layout-invalid",

        HealingFailureReason.InitialGeometryFailed => "initial-geometry-failed",

        HealingFailureReason.TooFewRingPoints => "too-few-ring-points",
        HealingFailureReason.TooFewUniqueVertices => "too-few-unique-vertices",
        HealingFailureReason.GridUnavailable => "grid-unavailable",
        HealingFailureReason.GridCoordinateCollision => "grid-coordinate-collision",
        HealingFailureReason.AllPointsCollinear => "all-points-collinear",
        HealingFailureReason.PointInsertionFailed => "point-insertion-failed",
        HealingFailureReason.SegmentConstraintFailed => "segment-constraint-failed",
        HealingFailureReason.EmptyWindingSurface => "empty-winding-surface",
        HealingFailureReason.UnconstrainedClassificationBoundary => "unconstrained-classification-boundary",
        HealingFailureReason.BoundaryRingBuildFailed => "boundary-ring-build-failed",

        HealingFailureReason.FixedRingInvalid => "fixed-ring-invalid",
        HealingFailureReason.BoundaryEdgeRepeated => "boundary-edge-repeated",
        HealingFailureReason.AmbiguousEdgeOwners => "ambiguous-edge-owners",
        HealingFailureReason.SameBlockEdgeOwners => "same-block-edge-owners",
        HealingFailureReason.OrientationConflict => "orientation-conflict",

        HealingFailureReason.BoundaryWithoutSurface => "boundary-without-surface",
        HealingFailureReason.BoundaryEdgeNotSplittable => "boundary-edge-not-splittable",
        HealingFailureReason.AmbiguousBoundarySplit => "ambiguous-boundary-split",
        HealingFailureReason.AlignedBoundary => "aligned-boundary",
        HealingFailureReason.AliasedBoundaryBuildFailed => "aliased-boundary-build-failed",
        HealingFailureReason.AliasedBoundaryTriangulationFailed => "aliased-boundary-triangulation-failed",
        HealingFailureReason.UnsafeInsertedVertexAlias => "unsafe-inserted-vertex-alias",
        HealingFailureReason.DuplicateSplitPlan => "duplicate-split-plan",
        HealingFailureReason.RingTooSmall => "ring-too-small",
        HealingFailureReason.SplitPlanNotConsumed => "split-plan-not-consumed",
        HealingFailureReason.CanonicalRingTooSmall => "canonical-ring-too-small",
        HealingFailureReason.ExistingGridCoordinateCollision => "existing-grid-coordinate-collision",
        HealingFailureReason.BoundaryAlignmentIterationLimit => "boundary-alignment-iteration-limit",
        HealingFailureReason.HoleClosingFailed => "hole-closing-failed",
        HealingFailureReason.OpenBoundariesRemain => "open-boundaries-remain",

        HealingFailureReason.CoplanarUnionPlaneFitFailed => "coplanar-union-plane-fit-failed",
        HealingFailureReason.CoplanarUnionRingCollectFailed => "coplanar-union-ring-collect-failed",
        HealingFailureReason.CoplanarUnionIngestFailed => "coplanar-union-ingest-failed",
        HealingFailureReason.CoplanarUnionRestitchFailed => "coplanar-union-restitch-failed",

        HealingFailureReason.CollinearCleanupResidualBoundary => "collinear-cleanup-residual-boundary",

        HealingFailureReason.CoordinateRepairFailed => "coordinate-repair-failed",

        HealingFailureReason.MeshHasNoComponents => "mesh-has-no-components",
        HealingFailureReason.BlockHasNoBoundary => "block-has-no-boundary",
        HealingFailureReason.StructuralSurfaceMustRemainPolygon => "structural-surface-must-remain-polygon",
        HealingFailureReason.RoundedTriangleCollapsed => "rounded-triangle-collapsed",
        HealingFailureReason.BlockHasNoRealTriangles => "block-has-no-real-triangles",
        HealingFailureReason.RoundedRingAreaCollapsed => "rounded-ring-area-collapsed",
        HealingFailureReason.RoundedRingVertexCollision => "rounded-ring-vertex-collision",
        HealingFailureReason.InteriorRingWithoutExterior => "interior-ring-without-exterior",
        HealingFailureReason.SurfaceExportEmpty => "surface-export-empty",
        HealingFailureReason.SurfaceExportInvalid => "surface-export-invalid",

        HealingFailureReason.SolidNotWatertight => "solid-not-watertight",
        HealingFailureReason.SolidOrientationConflict => "solid-orientation-conflict",
        HealingFailureReason.SolidSurfaceNotPlanar => "solid-surface-not-planar",
        HealingFailureReason.SolidComponentsOverlap => "solid-components-overlap",

        HealingFailureReason.UnexpectedException => "unexpected-exception",

        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason,
            "Neuer HealingFailureReason ohne Eintrag in ToWireString -- die Aussendarstellung ist ein "
            + "Datenbankvertrag und muss hier bewusst festgelegt werden."),
    };
}

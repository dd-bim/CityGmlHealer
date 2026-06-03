namespace CityGmlElements.Corrections;

[Flags]
/// <summary>
/// Correction flags that describe how a surface was repaired or normalized.
/// </summary>
public enum SurfaceCorrection
{
    None = 0,
    MissingGmlId = 1 << 0,
    PolygonsChanged = 1 << 1,
    HasInvalidPolygons = 1 << 2,
    NotPlanarPointsCorrected = 1 << 3,
    HasSingularPoints = 1 << 4,
    NewPolygons = 1 << 5,
    Merged = 1 << 6,
    ChangedTopology = 1 << 7,
    OverlappingRingsHealed = 1 << 8,
    InconsistentOrientationHealed = 1 << 9,
    MultipleComponentsHealed = 1 << 10,
    HasTouchingPoint = 1 << 11,
    SelfintersectionHealed = 1 << 12,
    GeometryChanged = 1 << 13,
    NewSurface = 1 << 14,
}

namespace CityGmlElements.Corrections;

[Flags]
/// <summary>
/// Correction flags that describe how a polygon was repaired or normalized.
/// </summary>
public enum PolygonCorrection
{
    None = 0,
    MissingGmlId = 1 << 0,
    RingsChanged = 1 << 1,
    HasInvalidRings = 1 << 2,
    Splitted = 1 << 3,
    NewPolygon = 1 << 4,
    NotPlanarPointsCorrected = 1 << 5,
    MergedToSurface = 1 << 6,
    InconsistentOrientation = 1 << 7,
    OverlappingRings = 1 << 8,
    Decomposed = 1 << 9,
    TouchingRings = 1 << 10,
    SelfintersectionHealed = 1 << 11,
}

namespace CityGmlElements.Corrections;

[Flags]
/// <summary>
/// Correction flags that describe how a linear ring was repaired or normalized.
/// </summary>
public enum LinearRingCorrection
{
    None = 0,
    DuplicateConsecutivePoints = 1 << 1,
    WrongOrientationInPolygon = 1 << 2,
    CoordinatesChanged = 1 << 3,
    NotPlanarPointsCorrected = 1 << 4,
    HasCoincidentEdges = 1 << 5,
    CollinearPointsRemoved = 1 << 6,
    Splitted = 1 << 7,
    NewLinearRing = 1 << 8,
    MergedToSurface = 1 << 9,
}

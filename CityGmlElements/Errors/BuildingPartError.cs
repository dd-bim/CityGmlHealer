namespace CityGmlElements.Errors;

[Flags]
/// <summary>
/// Validation errors that can occur on a building part.
/// </summary>
public enum BuildingPartError
{
    None = 0,
    NoValidSurfaces = 1 << 0,
    MissingGroundSurface = 1 << 1,
    MissingRoofSurface = 1 << 2,
    TooFewWallSurfaces = 1 << 3,
    SolidNotClosed = 1 << 4,
    HealingFailed = 1 << 5,
    SingularSurfacePoints = 1 << 6,
}

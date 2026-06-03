namespace CityGmlElements.Errors;

[Flags]
/// <summary>
/// Validation errors that can occur on a surface.
/// </summary>
public enum SurfaceError
{
    None = 0,
    NoValidPolygons = 1 << 0,
    NotPlanar = 1 << 1,
    OverlappingPolygons = 1 << 2,
    RemovedDueMerging = 1 << 7,
    HasInvalidPoints = 1 << 8,
    InvalidTopology = 1 << 9,
    Decomposed = 1 << 10,
    Removed = 1 << 11,
}

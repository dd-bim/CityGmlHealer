namespace CityGmlElements.Corrections;

[Flags]
public enum BuildingPartCorrection
{
    None = 0,
    MissingGmlId = 1 << 0,
    SurfacesChanged = 1 << 1,
    HasInvalidSurfaces = 1 << 2,
    SurfacesMerged = 1 << 3,
    HasNotPlanarSurfaces = 1 << 4,
    InvalidSurfacesRemoved = 1 << 5,
}

namespace CityGmlElements.Errors;

[Flags]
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
    //InvalidRepresentation = 1 << 1,
    //NotPlanar = 1 << 2,
    //NotPlanarPointsCorrected = 1 << 3,
    //InvalidPolygonsRemoved = 1 << 4,
    //OverlappingPolygons = 1 << 5,
    //
    //IdenticalPoin
}

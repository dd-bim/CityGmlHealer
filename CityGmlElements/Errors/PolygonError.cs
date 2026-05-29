namespace CityGmlElements.Errors;

[Flags]
public enum PolygonError
{
    None = 0,
    MissingExteriorRing = 1 << 0,
    InvalidExteriorRing = 1 << 1,
    InteriorRingOutside = 1 << 2,
    DisconnectedInterior = 1 << 3,
    OverlappingRings = 1 << 4,
    NestedHoles = 1 << 5,
    ZeroArea = 1 << 6,
    Tesselated = 1 << 7,
    RemovedDueMerging = 1 << 8,
    RemovedDueTopology = 1 << 9,
    Removed = 1 << 10,
    //OrientationMismatch = 1 << 1,
    //OverlappingRings = 1 << 2,
    //DisconnectedInterior = 1 << 3,
    //InteriorRingOutside = 1 << 4,
    //NestedHoles = 1 << 5,
    //InvalidRepresentation = 1 << 6,
    //NoExteriorRing = 1 << 7,
    //HasInvalidRings = 1 << 8,
    //MissingGmlId = 1 << 6,
}
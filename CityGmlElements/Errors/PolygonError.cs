namespace CityGmlElements.Errors;

[Flags]
/// <summary>
/// Validation errors that can occur on a polygon.
/// </summary>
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
}
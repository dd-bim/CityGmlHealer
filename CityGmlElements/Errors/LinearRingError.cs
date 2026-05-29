namespace CityGmlElements.Errors;

[Flags]
public enum LinearRingError
{
    None = 0,
    InvalidPosList = 1 << 0,
    TooFewPoints = 1 << 1,
    NotClosed = 1 << 2,
    ZeroArea = 1 << 3,
    SelfTouchingEdge = 1 << 4,
    SelfIntersection = 1 << 5,
    CollapsedToLower = 1 << 6,
    Decomposed = 1 << 7,
    HasInvalidPoints = 1 << 8,
    SelfTouchingPoint = 1 << 9,
    RemovedDueTopology = 1 << 10,
    Removed = 1 << 11,
    //NotClosed = 1 << 1,
    //DuplicateConsecutivePoints = 1 << 2,
    //ZeroArea = 1 << 3,
    //CollapsedToLower = 1 << 4,
    //SelfIntersection = 1 << 5,
    //SelfTouchingPoint = 1 << 6,
    //SelfTouchingEdge = 1 << 7,
    //Decomposed = 1 << 8,
    //InvalidRepresentation = 1 << 9,
    //WrongOrientationInPolygon = 1 << 10,
    //UnstableCorners = 1 << 11,
}
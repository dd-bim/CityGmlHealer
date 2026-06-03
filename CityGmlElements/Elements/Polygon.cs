using CityGmlElements.Corrections;
using CityGmlElements.Errors;

namespace CityGmlElements.Elements;

/// <summary>
/// Represents a polygon with one exterior ring and optional interior rings.
/// </summary>
public sealed record Polygon(
    string GmlId,
    PolygonError PolygonErrors,
    PolygonCorrection PolygonCorrections,
    LinearRing[] LinearRings,
    int PointCount);
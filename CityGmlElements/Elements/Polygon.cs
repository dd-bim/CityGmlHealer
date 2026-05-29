using CityGmlElements.Corrections;
using CityGmlElements.Errors;

namespace CityGmlElements.Elements;

public sealed record Polygon(
    string GmlId,
    PolygonError PolygonErrors,
    PolygonCorrection PolygonCorrections,
    LinearRing[] LinearRings,
    int PointCount);
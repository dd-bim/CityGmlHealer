using CityGmlElements.Corrections;
using CityGmlElements.Errors;

namespace CityGmlElements.Elements;

/// <summary>
/// Represents one surface of a building part and its polygon geometry.
/// </summary>
public sealed record Surface(
    SurfaceType SurfaceType,
    string GmlId,
    Dictionary<string, string> Attributes,
    SurfaceError SurfaceErrors,
    SurfaceCorrection SurfaceCorrections,
    Polygon[] Polygons,
    int RingCount, int PointCount);
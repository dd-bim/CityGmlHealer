using CityGmlElements.Corrections;
using CityGmlElements.Errors;

namespace CityGmlElements.Elements;

public sealed record Surface(
    SurfaceType SurfaceType,
    string GmlId,
    Dictionary<string, string> Attributes,
    SurfaceError SurfaceErrors,
    SurfaceCorrection SurfaceCorrections,
    Polygon[] Polygons,
    int RingCount, int PointCount);
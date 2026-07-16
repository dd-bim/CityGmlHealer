using CityGmlElements.Quality;

namespace CityGmlElements.Elements;

public sealed record Surface(SurfaceType SurfaceType, string GmlId,
    Dictionary<string, string> Attributes, QualityResult Quality, SurfaceGeometry Geometry);

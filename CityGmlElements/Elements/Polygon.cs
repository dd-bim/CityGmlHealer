using CityGmlElements.Quality;

namespace CityGmlElements.Elements;

public sealed record Polygon(string GmlId, QualityResult Quality, LinearRing[] LinearRings);

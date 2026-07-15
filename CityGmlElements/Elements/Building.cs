using CityGmlElements.Quality;

namespace CityGmlElements.Elements;

public sealed record Building(string GmlId, Dictionary<string, string> Attributes,
    BuildingPart[] BuildingParts, QualityResult Quality)
{
    public bool IsValid => Quality.IsValid;
    public string Log => Quality.ToLogString();
}

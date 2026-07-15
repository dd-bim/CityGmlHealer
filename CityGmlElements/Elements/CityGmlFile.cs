using CityGmlElements.Quality;

namespace CityGmlElements.Elements;

public sealed record CityGmlFile(string Filename, Building[] Buildings, QualityResult Quality)
{
    public bool IsValid => Quality.IsValid;
    public string Log => Quality.ToLogString();
}

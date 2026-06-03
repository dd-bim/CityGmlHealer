namespace CityGmlElements.Elements;

/// <summary>
/// Represents a parsed CityGML file with the buildings that were accepted for processing.
/// </summary>
public sealed record CityGmlFile(string Filename,
     Building[] Buildings,
     bool IsValid,
     string Log);

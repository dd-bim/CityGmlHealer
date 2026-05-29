namespace CityGmlElements.Elements;

public sealed record CityGmlFile(string Filename,
     Building[] Buildings,
     bool IsValid,
     string Log);

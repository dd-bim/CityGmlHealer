namespace CityGmlElements.Elements;

public sealed record Building(string GmlId,
      Dictionary<string, string> Attributes,
      BuildingPart[] BuildingParts,
      bool IsValid,
      string Log);
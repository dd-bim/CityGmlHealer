namespace CityGmlElements.Elements;

/// <summary>
/// Represents a CityGML building and its extracted building parts.
/// </summary>
public sealed record Building(string GmlId,
      Dictionary<string, string> Attributes,
      BuildingPart[] BuildingParts,
      bool IsValid,
      string Log);
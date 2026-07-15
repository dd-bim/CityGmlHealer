using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using System.Runtime.Intrinsics;
using System.Xml;
using System.Xml.Linq;

namespace CityGmlElements;

/// <summary>Versionsneutraler CityGML-Reader für die in der Healing-Pipeline benötigte Building-Geometrie.</summary>
public static class ReadCityGml
{
    private static readonly XNamespace Gml = "http://www.opengis.net/gml";

    public static CityGmlFile ReadCityGmlFile(in Precision precision, in string gmlFilePath, string[] buildingFunctions)
    {
        if (string.IsNullOrWhiteSpace(gmlFilePath) || !File.Exists(gmlFilePath))
            return new CityGmlFile(gmlFilePath ?? string.Empty, [], FailedFileQuality("IO_FILE_NOT_FOUND", gmlFilePath));

        var acceptedFunctions = buildingFunctions.Length == 0
            ? null
            : new HashSet<string>(buildingFunctions, StringComparer.OrdinalIgnoreCase);

        try
        {
            using var stream = new FileStream(gmlFilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, FileOptions.SequentialScan);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                CloseInput = false,
            });
            var buildings = new List<Building>();
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Building"
                    || !reader.NamespaceURI.Contains("citygml", StringComparison.OrdinalIgnoreCase))
                    continue;
                var element = (XElement)XNode.ReadFrom(reader);
                if (TryReadBuilding(in precision, acceptedFunctions, element, buildings.Count, out var building))
                    buildings.Add(building);
            }

            var issues = new List<QualityIssue>();
            if (buildings.Count == 0 || !buildings.Any(static building => building.IsValid))
                issues.Add(Issue("SE_CITYMODEL_NO_VALID_BUILDINGS", GeometryTargetKind.CityModel));
            return new CityGmlFile(Path.GetFileName(gmlFilePath), [.. buildings], CreateQuality(issues, []));
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return new CityGmlFile(Path.GetFileName(gmlFilePath), [],
                FailedFileQuality("XML_READ_FAILED", exception.Message));
        }
    }

    private static bool TryReadBuilding(in Precision precision, HashSet<string>? acceptedFunctions,
        XElement element, int buildingIndex, out Building building)
    {
        building = null!;
        if (acceptedFunctions is not null)
        {
            bool accepted = element.Elements().Where(static child => child.Name.LocalName == "function")
                .Select(static child => NormalizeFunction(child.Value))
                .Any(acceptedFunctions.Contains);
            if (!accepted) return false;
        }

        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        string? originalId = element.Attribute(Gml + "id")?.Value.Trim();
        string buildingId = EnsureId(originalId, $"building_{buildingIndex}", GeometryTargetKind.Building, issues, repairs);
        var attributes = ReadAttributes(element);
        var parts = new List<BuildingPart>();
        var partContainers = element.Elements().Where(static child => child.Name.LocalName == "consistsOfBuildingPart");
        int partIndex = 0;
        foreach (var container in partContainers)
        {
            var partElement = container.Elements().FirstOrDefault(static child => child.Name.LocalName == "BuildingPart");
            if (partElement is null) continue;
            parts.Add(ReadBuildingPart(in precision, partElement, buildingId, partIndex++));
        }

        if (parts.Count == 0)
            parts.Add(ReadGeometryOwner(in precision, element, buildingId, null, attributes));
        if (!parts.Any(static part => part.IsValid))
            issues.Add(Issue("SE_BUILDING_NO_VALID_BUILDING_PARTS", GeometryTargetKind.Building, buildingId));

        building = new Building(buildingId, attributes, [.. parts], CreateQuality(issues, repairs));
        return true;
    }

    private static BuildingPart ReadBuildingPart(in Precision precision, XElement element,
        string buildingId, int partIndex)
    {
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        string? originalId = element.Attribute(Gml + "id")?.Value.Trim();
        string partId = EnsureId(originalId, $"{buildingId}__part_{partIndex}",
            GeometryTargetKind.BuildingPart, issues, repairs);
        return ReadGeometryOwner(in precision, element, buildingId, partId, ReadAttributes(element), issues, repairs);
    }

    private static BuildingPart ReadGeometryOwner(in Precision precision, XElement element,
        string buildingId, string? partId, Dictionary<string, string> attributes,
        List<QualityIssue>? ownerIssues = null, List<RepairAction>? ownerRepairs = null)
    {
        ownerIssues ??= [];
        ownerRepairs ??= [];
        var points = new List<Vector256<double>>();
        var surfacePolygonOffsets = new List<int> { 0 };
        var polygonRingOffsets = new List<int> { 0 };
        var ringPointOffsets = new List<int> { 0 };
        var surfaces = ReadSurfaces(in precision, element, points, surfacePolygonOffsets,
            polygonRingOffsets, ringPointOffsets, out var min, out var max);

        AddBuildingPartStructureIssues(surfaces, partId ?? buildingId, ownerIssues);
        if (points.Count == 0)
            min = max = Vector256<double>.Zero;

        // Ein einziges, dauerhaftes Koordinatensystem fuer die gesamte weitere Pipeline. Der Anchor
        // liegt selbst auf dem konfigurierten Dezimalraster; damit ist spaeteres Runden relativer
        // Koordinaten exakt aequivalent zum Runden der absoluten Exportkoordinaten.
        var anchor = min + ((max - min) * 0.5);
        double anchorScale = double.Exp10(precision.Decimals);
        anchor = Vector256.Round(anchor * anchorScale) / anchorScale;
        if (points.Count != 0)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points);
            for (int i = 0; i < span.Length; i++)
                span[i] -= anchor;
            min -= anchor;
            max -= anchor;
        }

        return new BuildingPart(buildingId, partId, attributes, CreateQuality(ownerIssues, ownerRepairs),
            anchor, min, max, [.. points], [.. surfacePolygonOffsets], [.. polygonRingOffsets],
            [.. ringPointOffsets], surfaces);
    }

    private static Surface[] ReadSurfaces(in Precision precision, XElement parent,
        List<Vector256<double>> points, List<int> surfacePolygonOffsets,
        List<int> polygonRingOffsets, List<int> ringPointOffsets,
        out Vector256<double> min, out Vector256<double> max)
    {
        var surfaces = new List<Surface>();
        min = Vector256.Create(double.MaxValue);
        max = Vector256.Create(double.MinValue);

        foreach (var boundedBy in parent.Elements().Where(static child => child.Name.LocalName == "boundedBy"))
        {
            var surfaceElement = boundedBy.Elements().FirstOrDefault(static child =>
                child.Name.LocalName is "GroundSurface" or "WallSurface" or "RoofSurface");
            if (surfaceElement is null) continue;
            int surfaceIndex = surfaces.Count;
            SurfaceType type = surfaceElement.Name.LocalName switch
            {
                "GroundSurface" => SurfaceType.Ground,
                "RoofSurface" => SurfaceType.Roof,
                _ => SurfaceType.Wall,
            };
            var surfaceIssues = new List<QualityIssue>();
            var surfaceRepairs = new List<RepairAction>();
            string surfaceId = EnsureId(surfaceElement.Attribute(Gml + "id")?.Value.Trim(),
                $"surface_{surfaceIndex}", GeometryTargetKind.Surface, surfaceIssues, surfaceRepairs);
            var polygons = new List<Polygon>();

            foreach (var polygonElement in surfaceElement.Descendants()
                .Where(static descendant => descendant.Name.LocalName == "Polygon"))
            {
                int polygonIndex = polygonRingOffsets.Count - 1;
                var polygonIssues = new List<QualityIssue>();
                var polygonRepairs = new List<RepairAction>();
                string polygonId = EnsureId(polygonElement.Attribute(Gml + "id")?.Value.Trim(),
                    $"{surfaceId}__polygon_{polygons.Count}", GeometryTargetKind.Polygon,
                    polygonIssues, polygonRepairs);
                var rings = new List<LinearRing>();

                var exterior = polygonElement.Elements().FirstOrDefault(static child => child.Name.LocalName == "exterior");
                if (exterior is null)
                {
                    polygonIssues.Add(Issue(QualityCodes.PolygonMissingExterior, GeometryTargetKind.Polygon, polygonId,
                        surfaceIndex, polygonIndex));
                    rings.Add(InvalidRing(QualityCodes.PolygonMissingExterior, surfaceId, surfaceIndex, polygonIndex, 0));
                    ringPointOffsets.Add(points.Count);
                }
                else
                {
                    rings.Add(ReadRing(in precision, exterior, points, ringPointOffsets, ref min, ref max,
                        surfaceId, surfaceIndex, polygonIndex, 0, polygonIssues));
                }

                foreach (var interior in polygonElement.Elements().Where(static child => child.Name.LocalName == "interior"))
                    rings.Add(ReadRing(in precision, interior, points, ringPointOffsets, ref min, ref max,
                        surfaceId, surfaceIndex, polygonIndex, rings.Count, polygonIssues));

                polygonRingOffsets.Add(ringPointOffsets.Count - 1);
                polygons.Add(new Polygon(polygonId, CreateQuality(polygonIssues, polygonRepairs), [.. rings]));
            }

            if (polygons.Count == 0 || !polygons.Any(static polygon => polygon.Quality.IsValid))
                surfaceIssues.Add(Issue(QualityCodes.SurfaceNoValidPolygons, GeometryTargetKind.Surface,
                    surfaceId, surfaceIndex));
            else if (polygons.Any(static polygon => !polygon.Quality.IsValid))
                surfaceIssues.Add(Issue(QualityCodes.SurfaceInvalidPolygon, GeometryTargetKind.Surface,
                    surfaceId, surfaceIndex));
            surfacePolygonOffsets.Add(polygonRingOffsets.Count - 1);
            surfaces.Add(new Surface(type, surfaceId, ReadAttributes(surfaceElement),
                CreateQuality(surfaceIssues, surfaceRepairs), [.. polygons]));
        }
        return [.. surfaces];
    }

    private static LinearRing ReadRing(in Precision precision, XElement ringContainer,
        List<Vector256<double>> points, List<int> ringPointOffsets,
        ref Vector256<double> min, ref Vector256<double> max, string surfaceId,
        int surfaceIndex, int polygonIndex, int ringIndex, List<QualityIssue> polygonIssues)
    {
        string? posList = ringContainer.Descendants().FirstOrDefault(static element => element.Name.LocalName == "posList")?.Value;
        var target = new GeometryTarget(GeometryTargetKind.LinearRing, surfaceId,
            surfaceIndex, polygonIndex, ringIndex);
        string? errorCode = null;
        if (string.IsNullOrWhiteSpace(posList)
            || !LinearRing.TryParsePosList(in precision, posList, points, out errorCode,
                out bool closureAdjusted, ref min, ref max))
        {
            string code = errorCode ?? QualityCodes.XmlInvalidPosList;
            var issue = new QualityIssue(code, QualitySeverity.Error, QualityStage.Import, target, []);
            polygonIssues.Add(new QualityIssue(QualityCodes.PolygonInvalidRing, QualitySeverity.Error,
                QualityStage.Import, target, [new("cause", code)]));
            ringPointOffsets.Add(points.Count);
            return new LinearRing(new QualityResult(ValidationStatus.Invalid, [issue], []));
        }

        ringPointOffsets.Add(points.Count);
        if (!closureAdjusted) return new LinearRing(QualityResult.Valid);
        var repair = new RepairAction(QualityCodes.RingClosureAdjusted, RepairOutcome.Applied,
            QualityStage.Import, target, [], []);
        return new LinearRing(new QualityResult(ValidationStatus.Valid, [], [repair]));
    }

    private static LinearRing InvalidRing(string code, string id, int surface, int polygon, int ring)
        => new(new QualityResult(ValidationStatus.Invalid,
            [Issue(code, GeometryTargetKind.LinearRing, id, surface, polygon, ring)], []));

    private static void AddBuildingPartStructureIssues(Surface[] surfaces, string id, List<QualityIssue> issues)
    {
        var valid = surfaces.Where(static surface => surface.Quality.IsValid).ToArray();
        if (valid.Length == 0) issues.Add(Issue(QualityCodes.BuildingPartNoValidSurfaces, GeometryTargetKind.BuildingPart, id));
        if (!valid.Any(static surface => surface.SurfaceType == SurfaceType.Ground))
            issues.Add(Issue(QualityCodes.BuildingPartMissingGround, GeometryTargetKind.BuildingPart, id));
        if (!valid.Any(static surface => surface.SurfaceType == SurfaceType.Roof))
            issues.Add(Issue(QualityCodes.BuildingPartMissingRoof, GeometryTargetKind.BuildingPart, id));
        if (valid.Count(static surface => surface.SurfaceType == SurfaceType.Wall) < 3)
            issues.Add(Issue(QualityCodes.BuildingPartTooFewWalls, GeometryTargetKind.BuildingPart, id));
    }

    private static string EnsureId(string? value, string fallback, GeometryTargetKind kind,
        List<QualityIssue> issues, List<RepairAction> repairs)
    {
        if (!string.IsNullOrWhiteSpace(value)) return value;
        var target = new GeometryTarget(kind, fallback);
        issues.Add(new QualityIssue(QualityCodes.MissingGmlId, QualitySeverity.Warning,
            QualityStage.Import, target, []));
        repairs.Add(new RepairAction(QualityCodes.GeneratedGmlId, RepairOutcome.Applied,
            QualityStage.Import, target, [QualityCodes.MissingGmlId], []));
        return fallback;
    }

    private static Dictionary<string, string> ReadAttributes(XElement element)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in element.Elements().Where(static child => child.Name.LocalName.EndsWith("Attribute", StringComparison.Ordinal)))
        {
            string? name = attribute.Attribute("name")?.Value;
            var value = attribute.Elements().FirstOrDefault(static child => child.Name.LocalName == "value");
            if (!string.IsNullOrWhiteSpace(name) && value is not null) attributes[name] = value.Value.Trim();
        }
        return attributes;
    }

    private static string NormalizeFunction(string value)
    {
        value = value.Trim();
        int underscore = value.LastIndexOf('_');
        return underscore >= 0 && underscore + 1 < value.Length ? value[(underscore + 1)..] : value;
    }

    private static QualityResult CreateQuality(List<QualityIssue> issues, List<RepairAction> repairs)
        => new(issues.Any(static issue => issue.Severity == QualitySeverity.Error)
            ? ValidationStatus.Invalid : ValidationStatus.Valid, [.. issues], [.. repairs]);

    private static QualityIssue Issue(string code, GeometryTargetKind kind, string? id = null,
        int surface = -1, int polygon = -1, int ring = -1)
        => new(code, QualitySeverity.Error, QualityStage.Import,
            new GeometryTarget(kind, id, surface, polygon, ring), []);

    private static QualityResult FailedFileQuality(string code, string? detail)
        => new(ValidationStatus.Failed,
            [new QualityIssue(code, QualitySeverity.Error, QualityStage.Import,
                new GeometryTarget(GeometryTargetKind.CityModel),
                detail is null ? [] : [new QualityParameter("detail", detail)])], []);
}

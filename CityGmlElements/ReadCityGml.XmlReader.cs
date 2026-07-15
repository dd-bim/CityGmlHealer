using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using System.Runtime.Intrinsics;
using System.Xml;

namespace CityGmlElements;

public static partial class ReadCityGml
{
    private sealed class GeometryAccumulator
    {
        public readonly List<Vector256<double>> Points = new(64);
        public readonly List<int> SurfacePolygonOffsets = new(16) { 0 };
        public readonly List<int> PolygonRingOffsets = new(16) { 0 };
        public readonly List<int> RingPointOffsets = new(16) { 0 };
        public readonly List<Surface> Surfaces = new(16);
        public Vector256<double> Min = Vector256.Create(double.MaxValue);
        public Vector256<double> Max = Vector256.Create(double.MinValue);
    }

    private static bool TryReadBuilding(in Precision precision, HashSet<string>? acceptedFunctions,
        XmlReader reader, int buildingIndex, out Building building)
    {
        building = null!;
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        string? originalId = reader.GetAttribute("id", GmlNamespace)?.Trim();
        string buildingId = EnsureId(originalId, $"building_{buildingIndex}",
            GeometryTargetKind.Building, issues, repairs);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = new List<BuildingPart>(1);
        var geometry = new GeometryAccumulator();
        bool accepted = acceptedFunctions is null;
        bool functionSeen = false;
        bool hasValidPart = false;
        int partIndex = 0;
        int depth = reader.Depth;

        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != depth + 1) continue;

                string localName = reader.LocalName;
                if (localName == "function")
                {
                    functionSeen = true;
                    string function = NormalizeFunction(ReadElementText(reader));
                    accepted |= acceptedFunctions?.Contains(function) == true;
                }
                else if (localName.EndsWith("Attribute", StringComparison.Ordinal))
                    ReadAttribute(reader, attributes);
                else if (localName == "consistsOfBuildingPart")
                {
                    if (acceptedFunctions is not null && functionSeen && !accepted)
                    {
                        SkipElement(reader);
                        continue;
                    }
                    if (!TryReadBuildingPartContainer(in precision, reader, buildingId,
                        partIndex, out var part))
                        continue;
                    partIndex++;
                    hasValidPart |= part.IsValid;
                    parts.Add(part);
                }
                else if (localName == "boundedBy")
                {
                    if (acceptedFunctions is not null && functionSeen && !accepted)
                        SkipElement(reader);
                    else
                        ReadBoundedBy(in precision, reader, geometry);
                }
            }
        }

        if (!accepted) return false;
        if (parts.Count == 0)
        {
            var part = CreateBuildingPart(in precision, geometry, buildingId, null, attributes,
                new List<QualityIssue>(), new List<RepairAction>());
            hasValidPart = part.IsValid;
            parts.Add(part);
        }
        if (!hasValidPart)
            issues.Add(Issue("SE_BUILDING_NO_VALID_BUILDING_PARTS", GeometryTargetKind.Building, buildingId));
        building = new Building(buildingId, attributes, [.. parts], CreateQuality(issues, repairs));
        return true;
    }

    private static bool TryReadBuildingPartContainer(in Precision precision, XmlReader reader,
        string buildingId, int partIndex, out BuildingPart part)
    {
        part = null!;
        int depth = reader.Depth;
        if (reader.IsEmptyElement) return false;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "BuildingPart") continue;
            part = ReadBuildingPart(in precision, reader, buildingId, partIndex);
            while (!(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) && reader.Read()) { }
            return true;
        }
        return false;
    }

    private static BuildingPart ReadBuildingPart(in Precision precision, XmlReader reader,
        string buildingId, int partIndex)
    {
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        string? originalId = reader.GetAttribute("id", GmlNamespace)?.Trim();
        string partId = EnsureId(originalId, $"{buildingId}__part_{partIndex}",
            GeometryTargetKind.BuildingPart, issues, repairs);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var geometry = new GeometryAccumulator();
        int depth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != depth + 1) continue;
                if (reader.LocalName.EndsWith("Attribute", StringComparison.Ordinal))
                    ReadAttribute(reader, attributes);
                else if (reader.LocalName == "boundedBy")
                    ReadBoundedBy(in precision, reader, geometry);
            }
        }
        return CreateBuildingPart(in precision, geometry, buildingId, partId, attributes, issues, repairs);
    }

    private static void ReadBoundedBy(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry)
    {
        int depth = reader.Depth;
        if (reader.IsEmptyElement) return;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != depth + 1
                || reader.LocalName is not ("GroundSurface" or "WallSurface" or "RoofSurface"))
                continue;
            geometry.Surfaces.Add(ReadSurface(in precision, reader, geometry));
            while (!(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) && reader.Read()) { }
            break;
        }
    }

    private static Surface ReadSurface(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry)
    {
        int surfaceIndex = geometry.Surfaces.Count;
        SurfaceType type = reader.LocalName switch
        {
            "GroundSurface" => SurfaceType.Ground,
            "RoofSurface" => SurfaceType.Roof,
            _ => SurfaceType.Wall,
        };
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        string surfaceId = EnsureId(reader.GetAttribute("id", GmlNamespace)?.Trim(),
            $"surface_{surfaceIndex}", GeometryTargetKind.Surface, issues, repairs);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var polygons = new List<Polygon>(1);
        int depth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.Depth == depth + 1
                    && reader.LocalName.EndsWith("Attribute", StringComparison.Ordinal))
                    ReadAttribute(reader, attributes);
                else if (reader.LocalName == "Polygon")
                    polygons.Add(ReadPolygon(in precision, reader, geometry, surfaceId,
                        surfaceIndex, polygons.Count));
            }
        }

        bool hasValid = false, hasInvalid = false;
        foreach (var polygon in polygons)
        {
            hasValid |= polygon.Quality.IsValid;
            hasInvalid |= !polygon.Quality.IsValid;
        }
        if (!hasValid)
            issues.Add(Issue(QualityCodes.SurfaceNoValidPolygons, GeometryTargetKind.Surface,
                surfaceId, surfaceIndex));
        else if (hasInvalid)
            issues.Add(Issue(QualityCodes.SurfaceInvalidPolygon, GeometryTargetKind.Surface,
                surfaceId, surfaceIndex));
        geometry.SurfacePolygonOffsets.Add(geometry.PolygonRingOffsets.Count - 1);
        return new Surface(type, surfaceId, attributes, CreateQuality(issues, repairs), [.. polygons]);
    }

    private static Polygon ReadPolygon(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry, string surfaceId, int surfaceIndex, int localPolygonIndex)
    {
        int polygonIndex = geometry.PolygonRingOffsets.Count - 1;
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        var rings = new List<LinearRing>(1);
        string polygonId = EnsureId(reader.GetAttribute("id", GmlNamespace)?.Trim(),
            $"{surfaceId}__polygon_{localPolygonIndex}", GeometryTargetKind.Polygon, issues, repairs);
        bool exteriorSeen = false;
        int depth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != depth + 1) continue;
                if (reader.LocalName == "exterior")
                {
                    exteriorSeen = true;
                    rings.Add(ReadRing(in precision, reader, geometry, surfaceId,
                        surfaceIndex, polygonIndex, 0, issues));
                }
                else if (reader.LocalName == "interior")
                {
                    if (!exteriorSeen) AddMissingExterior();
                    rings.Add(ReadRing(in precision, reader, geometry, surfaceId,
                        surfaceIndex, polygonIndex, rings.Count, issues));
                }
            }
        }
        if (!exteriorSeen) AddMissingExterior();
        geometry.PolygonRingOffsets.Add(geometry.RingPointOffsets.Count - 1);
        return new Polygon(polygonId, CreateQuality(issues, repairs), [.. rings]);

        void AddMissingExterior()
        {
            if (exteriorSeen) return;
            exteriorSeen = true;
            issues.Add(Issue(QualityCodes.PolygonMissingExterior, GeometryTargetKind.Polygon,
                polygonId, surfaceIndex, polygonIndex));
            rings.Add(InvalidRing(QualityCodes.PolygonMissingExterior, surfaceId,
                surfaceIndex, polygonIndex, 0));
            geometry.RingPointOffsets.Add(geometry.Points.Count);
        }
    }

    private static LinearRing ReadRing(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry, string surfaceId, int surfaceIndex, int polygonIndex,
        int ringIndex, List<QualityIssue> polygonIssues)
    {
        string? posList = null;
        int depth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "posList"
                    || posList is not null)
                    continue;
                posList = ReadElementText(reader);
            }
        }
        var target = new GeometryTarget(GeometryTargetKind.LinearRing, surfaceId,
            surfaceIndex, polygonIndex, ringIndex);
        string? errorCode = null;
        if (string.IsNullOrWhiteSpace(posList)
            || !LinearRing.TryParsePosList(in precision, posList, geometry.Points, out errorCode,
                out bool closureAdjusted, ref geometry.Min, ref geometry.Max))
        {
            string code = errorCode ?? QualityCodes.XmlInvalidPosList;
            var issue = new QualityIssue(code, QualitySeverity.Error, QualityStage.Import, target, []);
            polygonIssues.Add(new QualityIssue(QualityCodes.PolygonInvalidRing,
                QualitySeverity.Error, QualityStage.Import, target, [new("cause", code)]));
            geometry.RingPointOffsets.Add(geometry.Points.Count);
            return new LinearRing(new QualityResult(ValidationStatus.Invalid, [issue], []));
        }
        geometry.RingPointOffsets.Add(geometry.Points.Count);
        if (!closureAdjusted) return new LinearRing(QualityResult.Valid);
        return new LinearRing(new QualityResult(ValidationStatus.Valid, [],
            [new RepairAction(QualityCodes.RingClosureAdjusted, RepairOutcome.Applied,
                QualityStage.Import, target, [], [])]));
    }

    private static BuildingPart CreateBuildingPart(in Precision precision,
        GeometryAccumulator geometry, string buildingId, string? partId,
        Dictionary<string, string> attributes, List<QualityIssue> issues,
        List<RepairAction> repairs)
    {
        var surfaces = geometry.Surfaces.ToArray();
        AddBuildingPartStructureIssues(surfaces, partId ?? buildingId, issues);
        if (geometry.Points.Count == 0)
            geometry.Min = geometry.Max = Vector256<double>.Zero;
        else
        {
            // Ringabschluss-Wiederholungen werden beim Import verworfen. Die BoundingBox darf daher
            // nicht von einer nicht gespeicherten, lediglich toleranznahen Schlusskoordinate abhängen.
            geometry.Min = Vector256.Create(double.MaxValue);
            geometry.Max = Vector256.Create(double.MinValue);
            foreach (var point in geometry.Points)
            {
                geometry.Min = Vector256.Min(geometry.Min, point);
                geometry.Max = Vector256.Max(geometry.Max, point);
            }
        }
        var anchor = geometry.Min + ((geometry.Max - geometry.Min) * 0.5);
        double scale = double.Exp10(precision.Decimals);
        anchor = Vector256.Round(anchor * scale) / scale;
        if (geometry.Points.Count != 0)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(geometry.Points);
            for (int i = 0; i < span.Length; i++) span[i] -= anchor;
            geometry.Min -= anchor;
            geometry.Max -= anchor;
        }
        return new BuildingPart(buildingId, partId, attributes, CreateQuality(issues, repairs),
            anchor, geometry.Min, geometry.Max, geometry.Points.ToArray(),
            geometry.SurfacePolygonOffsets.ToArray(), geometry.PolygonRingOffsets.ToArray(),
            geometry.RingPointOffsets.ToArray(), surfaces);
    }

    private static void ReadAttribute(XmlReader reader, Dictionary<string, string> attributes)
    {
        string? name = reader.GetAttribute("name");
        string? value = null;
        int depth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == depth + 1
                    && reader.LocalName == "value")
                    value = ReadElementText(reader);
            }
        }
        if (!string.IsNullOrWhiteSpace(name) && value is not null)
            attributes[name] = value.Trim();
    }

    private static string ReadElementText(XmlReader reader)
    {
        int depth = reader.Depth;
        if (reader.IsEmptyElement) return string.Empty;
        string? value = null;
        System.Text.StringBuilder? builder = null;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA
                or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace))
                continue;
            if (value is null) value = reader.Value;
            else
            {
                builder ??= new System.Text.StringBuilder(value);
                builder.Append(reader.Value);
            }
        }
        return builder?.ToString() ?? value ?? string.Empty;
    }

    private static void SkipElement(XmlReader reader)
    {
        int depth = reader.Depth;
        if (reader.IsEmptyElement) return;
        while (reader.Read())
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth)
                return;
    }
}

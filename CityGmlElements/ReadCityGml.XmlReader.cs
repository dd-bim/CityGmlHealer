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
        public readonly List<int> SurfacePosListOffsets = new(16) { 0 };
        public readonly List<int> PosListPointOffsets = new(16) { 0 };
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

        var (finalParts, anchor, min, max, points, offsets) = ApplyBuildingAnchor(in precision, parts);
        building = new Building(buildingId, attributes, CreateQuality(issues, repairs),
            anchor, min, max, points, offsets, finalParts);
        return true;
    }

    /// <summary>
    /// Vereinheitlicht das Koordinatensystem aller Teile EINES Buildings: jedes <see cref="BuildingPart"/>
    /// aus <paramref name="parts"/> trägt bis hierhin noch ABSOLUTE (unverschobene) Koordinaten
    /// (<see cref="CreateBuildingPart"/> lässt <see cref="BuildingPart.Anchor"/> bewusst auf
    /// <see cref="Vector256{Double}.Zero"/>). Bestimmt den gemeinsamen, auf
    /// <see cref="Precision.Decimals"/> gerundeten Anchor über die kombinierte BoundingBox, verschiebt
    /// jedes Teil dorthin und schreibt alle Punkte in EIN gemeinsames Backing-Array
    /// (<see cref="Building.Points"/>); jedes <see cref="BuildingPart.Points"/> wird eine
    /// kopierfreie Sicht (<see cref="ReadOnlyMemory{T}"/>) auf seinen Bereich darin.
    /// </summary>
    private static (BuildingPart[] Parts, Vector256<double> Anchor, Vector256<double> Min,
        Vector256<double> Max, Vector256<double>[] Points, int[] PartPointOffsets)
        ApplyBuildingAnchor(in Precision precision, List<BuildingPart> parts)
    {
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
        int totalPoints = 0;
        foreach (var part in parts)
        {
            totalPoints += part.Points.Length;
            if (part.Points.Length == 0) continue;
            min = Vector256.Min(min, part.Min);
            max = Vector256.Max(max, part.Max);
        }
        if (totalPoints == 0)
            min = max = Vector256<double>.Zero;

        var anchor = min + ((max - min) * 0.5);
        double scale = double.Exp10(precision.Decimals);
        anchor = Vector256.Round(anchor * scale) / scale;

        var points = new Vector256<double>[totalPoints];
        var offsets = new int[parts.Count + 1];
        var finalParts = new BuildingPart[parts.Count];
        int cursor = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            offsets[i] = cursor;
            var source = part.Points.Span;
            var destination = points.AsSpan(cursor, source.Length);
            for (int p = 0; p < source.Length; p++)
                destination[p] = source[p] - anchor;
            finalParts[i] = part with
            {
                Anchor = anchor,
                Min = source.Length == 0 ? Vector256<double>.Zero : part.Min - anchor,
                Max = source.Length == 0 ? Vector256<double>.Zero : part.Max - anchor,
                Points = points.AsMemory(cursor, source.Length),
            };
            cursor += source.Length;
        }
        offsets[parts.Count] = cursor;
        return (finalParts, anchor, min - anchor, max - anchor, points, offsets);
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
        SurfaceGeometry? surfaceGeometry = null;
        int extraGeometryCount = 0;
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
                {
                    // Reale Daten enthalten immer genau ein Polygon je Surface (Solid-Validierungs-
                    // Invariante 4 verlangt das ohnehin von der Ausgabe). Ein weiteres Vorkommen wird
                    // NICHT gelesen (kein Punkt-/Ring-Seiteneffekt auf den Accumulator), sondern nur
                    // als Qualitätsproblem vermerkt; das erste Polygon bleibt maßgeblich.
                    if (surfaceGeometry is null)
                        surfaceGeometry = ReadPolygon(in precision, reader, geometry, surfaceId, surfaceIndex);
                    else
                    {
                        extraGeometryCount++;
                        SkipElement(reader);
                    }
                }
                else if (reader.LocalName == "TriangulatedSurface")
                {
                    if (surfaceGeometry is null)
                        surfaceGeometry = ReadTriangulatedSurface(in precision, reader, geometry, surfaceId, surfaceIndex);
                    else
                    {
                        extraGeometryCount++;
                        SkipElement(reader);
                    }
                }
            }
        }

        if (extraGeometryCount > 0)
            issues.Add(Issue(QualityCodes.SurfaceMultipleGeometriesIgnored, GeometryTargetKind.Surface,
                surfaceId, surfaceIndex));

        if (surfaceGeometry is null)
        {
            issues.Add(Issue(QualityCodes.SurfaceNoValidGeometry, GeometryTargetKind.Surface,
                surfaceId, surfaceIndex));
            surfaceGeometry = new SurfaceGeometry($"{surfaceId}__polygon_0", QualityResult.Valid,
                GeometryType.Polygon, []);
        }
        else if (!surfaceGeometry.Quality.IsValid)
            issues.Add(Issue(QualityCodes.SurfaceInvalidGeometry, GeometryTargetKind.Surface,
                surfaceId, surfaceIndex));

        geometry.SurfacePosListOffsets.Add(geometry.PosListPointOffsets.Count - 1);
        return new Surface(type, surfaceId, attributes, CreateQuality(issues, repairs), surfaceGeometry);
    }

    private static SurfaceGeometry ReadPolygon(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry, string surfaceId, int surfaceIndex)
    {
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        var posLists = new List<PosList>(1);
        string polygonId = EnsureId(reader.GetAttribute("id", GmlNamespace)?.Trim(),
            $"{surfaceId}__polygon_0", GeometryTargetKind.SurfaceGeometry, issues, repairs);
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
                    posLists.Add(ReadPosList(in precision, reader, geometry, surfaceId,
                        surfaceIndex, 0, 0, issues));
                }
                else if (reader.LocalName == "interior")
                {
                    if (!exteriorSeen) AddMissingExterior();
                    posLists.Add(ReadPosList(in precision, reader, geometry, surfaceId,
                        surfaceIndex, 0, posLists.Count, issues));
                }
            }
        }
        if (!exteriorSeen) AddMissingExterior();
        return new SurfaceGeometry(polygonId, CreateQuality(issues, repairs), GeometryType.Polygon, [.. posLists]);

        void AddMissingExterior()
        {
            if (exteriorSeen) return;
            exteriorSeen = true;
            issues.Add(Issue(QualityCodes.GeometryMissingExterior, GeometryTargetKind.SurfaceGeometry,
                polygonId, surfaceIndex, 0));
            posLists.Add(InvalidPosList(QualityCodes.GeometryMissingExterior, surfaceId,
                surfaceIndex, 0, 0));
            geometry.PosListPointOffsets.Add(geometry.Points.Count);
        }
    }

    /// <summary>
    /// Best-effort-Import eines <c>gml:TriangulatedSurface</c> (in getesteten Realdaten bislang nicht
    /// vorgekommen, siehe CLAUDE.md). Jedes <c>gml:Triangle</c> wird eine eigene PosList ohne Loch-
    /// Hierarchie -- exakt das Gegenstück zum Export gelockerter Surfaces in <c>SurfaceExport</c>.
    /// </summary>
    private static SurfaceGeometry ReadTriangulatedSurface(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry, string surfaceId, int surfaceIndex)
    {
        var issues = new List<QualityIssue>();
        var repairs = new List<RepairAction>();
        var posLists = new List<PosList>();
        string geometryId = EnsureId(reader.GetAttribute("id", GmlNamespace)?.Trim(),
            $"{surfaceId}__tin", GeometryTargetKind.SurfaceGeometry, issues, repairs);
        int depth = reader.Depth;
        int triangleIndex = 0;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Triangle") continue;
                posLists.Add(ReadTrianglePosList(in precision, reader, geometry, surfaceId, surfaceIndex,
                    triangleIndex, issues));
                triangleIndex++;
            }
        }
        if (posLists.Count == 0)
            issues.Add(Issue(QualityCodes.GeometryMissingExterior, GeometryTargetKind.SurfaceGeometry,
                geometryId, surfaceIndex, 0));
        return new SurfaceGeometry(geometryId, CreateQuality(issues, repairs),
            GeometryType.TriangulatedSurface, [.. posLists]);
    }

    private static PosList ReadTrianglePosList(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry, string surfaceId, int surfaceIndex, int triangleIndex,
        List<QualityIssue> geometryIssues)
    {
        int depth = reader.Depth;
        PosList? result = null;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "exterior"
                    || result is not null)
                    continue;
                result = ReadPosList(in precision, reader, geometry, surfaceId, surfaceIndex,
                    triangleIndex, 0, geometryIssues);
            }
        }
        if (result is not null) return result;
        geometry.PosListPointOffsets.Add(geometry.Points.Count);
        return InvalidPosList(QualityCodes.GeometryMissingExterior, surfaceId, surfaceIndex, triangleIndex, 0);
    }

    private static PosList ReadPosList(in Precision precision, XmlReader reader,
        GeometryAccumulator geometry, string surfaceId, int surfaceIndex, int geometryIndex,
        int posListIndex, List<QualityIssue> geometryIssues)
    {
        string? posListText = null;
        int depth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "posList"
                    || posListText is not null)
                    continue;
                posListText = ReadElementText(reader);
            }
        }
        var target = new GeometryTarget(GeometryTargetKind.PosList, surfaceId,
            surfaceIndex, geometryIndex, posListIndex);
        string? errorCode = null;
        if (string.IsNullOrWhiteSpace(posListText)
            || !PosList.TryParsePosList(in precision, posListText, geometry.Points, out errorCode,
                out bool closureAdjusted, ref geometry.Min, ref geometry.Max))
        {
            string code = errorCode ?? QualityCodes.XmlInvalidPosList;
            var issue = new QualityIssue(code, QualitySeverity.Error, QualityStage.Import, target, []);
            geometryIssues.Add(new QualityIssue(QualityCodes.GeometryInvalidPosList,
                QualitySeverity.Error, QualityStage.Import, target, [new("cause", code)]));
            geometry.PosListPointOffsets.Add(geometry.Points.Count);
            return new PosList(new QualityResult(ValidationStatus.Invalid, [issue], []));
        }
        geometry.PosListPointOffsets.Add(geometry.Points.Count);
        if (!closureAdjusted) return new PosList(QualityResult.Valid);
        return new PosList(new QualityResult(ValidationStatus.Valid, [],
            [new RepairAction(QualityCodes.PosListClosureAdjusted, RepairOutcome.Applied,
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
        // Der Anchor wird erst auf Building-Ebene ueber ALLE Teile bestimmt (siehe
        // ApplyBuildingAnchor), damit jedes Teil desselben Gebaeudes dasselbe Koordinatensystem
        // teilt. Punkte/Min/Max bleiben hier bewusst in absoluten (UTM-)Koordinaten.
        return new BuildingPart(buildingId, partId, attributes, CreateQuality(issues, repairs),
            Vector256<double>.Zero, geometry.Min, geometry.Max, geometry.Points.ToArray(),
            geometry.SurfacePosListOffsets.ToArray(), geometry.PosListPointOffsets.ToArray(), surfaces);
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

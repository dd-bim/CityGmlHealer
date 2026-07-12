using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;

using System.Collections.Generic;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Xml.Linq;

namespace CityGmlElements;

/// <summary>
/// Liest CityGML-1.0-Gebäudedaten per LINQ-to-XML ein und wandelt sie in das interne
/// Domänenmodell (<see cref="Building"/>/<see cref="BuildingPart"/>/<see cref="Surface"/>/
/// <see cref="Polygon"/>/<see cref="LinearRing"/>) um. Fehler werden hier nicht geworfen,
/// sondern als Flags (<see cref="BuildingPartError"/>, <see cref="SurfaceError"/> usw.) an den
/// jeweiligen Objekten gesammelt — die Healing-Pipeline entscheidet später, was damit passiert.
/// </summary>
public static class ReadCityGml
{
    /// <summary>
    /// Lädt eine CityGML-Datei, wendet optional einen Filter für Gebäude-Funktionscodes an
    /// (siehe <paramref name="buildingFunctions"/>) und extrahiert Gebäude samt BuildingParts.
    /// Wenn <paramref name="buildingFunctions"/> leer ist oder keinen Eintrag enthält, werden
    /// alle Gebäude eingelesen, ohne eine Funktionskategorie zu prüfen.
    /// </summary>
    /// <param name="precision">Rundungs-/Toleranzeinstellungen für das Parsen der Geometrie.</param>
    /// <param name="gmlFilePath">Pfad zur CityGML-Datei.</param>
    /// <param name="buildingFunctions">Optionale erlaubte Gebäudefunktions-Codes (z. B. "1000" für Wohngebäude). Wenn die Liste leer ist, wird keine Kategorieprüfung angewendet.</param>
    /// <returns>Das eingelesene Datei-Modell inklusive aller gefilterten oder aller unbegrenzten Gebäude.</returns>
    public static CityGmlFile ReadCityGmlFile(in Precision precision, in string gmlFilePath, string[] buildingFunctions)
    {
        if (string.IsNullOrWhiteSpace(gmlFilePath))
        {
            string error = "GML file path is null or empty.";
            return new CityGmlFile(string.Empty, [], false, error);
        }
        if (!File.Exists(gmlFilePath))
        {
            string error = $"GML file not found at path: {gmlFilePath}";
            return new CityGmlFile(gmlFilePath, [], false, error);
        }

        var doc = XDocument.Load(gmlFilePath);

        XNamespace nsGml = "http://www.opengis.net/gml";
        XNamespace nsBldg = "http://www.opengis.net/citygml/building/1.0";
        XNamespace nsGen = "http://www.opengis.net/citygml/generics/1.0";

        var buildings = new List<Building>();
        foreach (var buildingElem in doc.Descendants(nsBldg + "Building"))
        {
            if (ReadBuilding(precision, buildingFunctions, buildingElem, nsBldg, nsGml, nsGen, out var building))
                buildings.Add(building!);
        }

        bool isValid = buildings.Count > 0 && buildings.Any(b => b.IsValid);
        string log = isValid ? string.Empty : "No valid Buildings found in the GML file.";
        return new CityGmlFile(Path.GetFileName(gmlFilePath), [.. buildings], isValid, log);
    }

    #region Readers

    /// <summary>
    /// Liest ein einzelnes <c>bldg:Building</c>-Element ein. Liefert <c>false</c>, wenn das
    /// Gebäude anhand seines Funktionscodes nicht zu den gewünschten <paramref name="buildingFunctions"/>
    /// gehört, sofern ein Filter angegeben wurde (dann wird es komplett übersprungen, nicht einmal
    /// als ungültig aufgenommen). Wenn <paramref name="buildingFunctions"/> leer ist, wird keine
    /// Kategorieprüfung angewendet.
    /// </summary>
    private static bool ReadBuilding(in Precision precision, string[] buildingFunctions,
        XElement buildingElem, XNamespace nsBldg, XNamespace nsGml, XNamespace nsGen, out Building? building)
    {
        // CityGML-Funktionscode-Konvention: "..._XXXX", wobei XXXX (genau 4 Zeichen) der
        // eigentliche Funktionscode ist (z. B. "1000" = Wohngebäude). Ohne passenden Suffix
        // oder mit einem Code außerhalb von buildingFunctions wird das Gebäude ignoriert.
        var function = buildingElem.Element(nsBldg + "function")?.Value ?? string.Empty;
        if (string.IsNullOrEmpty(function))
        {
            building = null;
            return false;
        }
        int underlineIndex = function.LastIndexOf('_');
        if (underlineIndex < 0 || underlineIndex + 5 != function.Length)
        {
            building = null;
            return false;
        }
        if (buildingFunctions.Length > 0)
        {
            string buildingFunction = function[(underlineIndex + 1)..];
            if (!buildingFunctions.Contains(buildingFunction, StringComparer.InvariantCultureIgnoreCase))
            {
                building = null;
                return false;
            }
        }

        string buildingId = buildingElem.Attribute(nsGml + "id")?.Value?.Trim() ?? string.Empty;
        bool isValid = true;
        var logList = new List<string>();

        if (string.IsNullOrEmpty(buildingId))
        {
            buildingId = Guid.NewGuid().ToString();
            logList.Add("Building has no gml:id, generated fallback.");
            isValid = false;
        }

        var attributes = ReadAttributes(buildingElem, nsGen);
        var buildingParts = new List<BuildingPart>();

        var parts = buildingElem.Elements(nsBldg + "consistsOfBuildingPart").ToList();

        if (parts.Count == 0)
        {
            var points = new List<Vector256<double>>();
            var surfacePolygonIndices = new List<int>() { 0 };
            var polygonRingIndices = new List<int>() { 0 };
            var ringPointIndices = new List<int>() { 0 };
            var surfaces = ReadSurfaces(precision, buildingElem, nsBldg, nsGml, nsGen,
                points, surfacePolygonIndices, polygonRingIndices, ringPointIndices,
                out var min, out var max);
            var part = GetBuildingPart(buildingId, null, attributes,
                    BuildingPartError.None, BuildingPartCorrection.None, surfaces,
                    points, surfacePolygonIndices, polygonRingIndices, ringPointIndices,
                    min, max);
            buildingParts.Add(part);
            if (part.BuildingPartErrors != BuildingPartError.None)
            {
                logList.Add($"Building {buildingId} has no BuildingParts and no Surfaces.");
                isValid = false;
            }
        }
        else
        {
            int validCount = 0;
            foreach (var consistsOf in parts)
            {
                var partElem = consistsOf.Element(nsBldg + "BuildingPart");
                if (partElem == null) continue;
                var part = ReadBuildingPart(precision, partElem, buildingId, nsBldg, nsGml, nsGen);
                buildingParts.Add(part);
                if (part.BuildingPartErrors == BuildingPartError.None)
                {
                    validCount++;
                }
            }
            if (validCount == 0)
            {
                logList.Add($"Building {buildingId} has no valid BuildingParts.");
                isValid = false;
            }
        }

        building = new Building(
            GmlId: buildingId,
            Attributes: attributes,
            BuildingParts: [.. buildingParts],
            IsValid: isValid,
            Log: logList.Count > 0 ? string.Join("; ", logList) : string.Empty);
        return true;
    }

    /// <summary>
    /// Baut das <see cref="BuildingPart"/>-Objekt zusammen und ergänzt <paramref name="buildingPartErrors"/>
    /// um die aus den Surfaces ableitbaren Struktur-Fehler (fehlender Ground/Roof, zu wenige Wände).
    /// </summary>
    private static BuildingPart GetBuildingPart(string buildingId, string? partId, Dictionary<string, string> attributes, BuildingPartError buildingPartErrors, BuildingPartCorrection buildingPartCorrections, Surface[] surfaces,
        List<Vector256<double>> Points,
        List<int> SurfacePolygonIndices,
        List<int> PolygonRingIndices,
        List<int> RingPointIndices,
        in Vector256<double> min, in Vector256<double> max)
    {
        buildingPartErrors |= GetBuildingPartErrorFlags(surfaces);

        return new BuildingPart(
            BuildingGmlId: buildingId,
            PartGmlId: partId,
            Attributes: attributes,
            BuildingPartErrors: buildingPartErrors,
            BuildingPartCorrections: buildingPartCorrections,
            Min: min,
            Max: max,
            Points: [.. Points],
            SurfacePolygonIndices: [.. SurfacePolygonIndices],
            PolygonRingIndices: [.. PolygonRingIndices],
            RingPointIndices: [.. RingPointIndices],
            Surfaces: surfaces);
    }

    /// <summary>
    /// Prüft rein strukturell (ohne Geometrie), ob mindestens ein Ground, ein Roof und drei
    /// Wände vorhanden sind — die Mindestvoraussetzung, damit <c>BuildingPartSolid.TryHeal</c>
    /// überhaupt einen Heilungsversuch unternimmt.
    /// </summary>
    private static BuildingPartError GetBuildingPartErrorFlags(Surface[] surfaces)
    {
        if (surfaces.Length == 0)
        {
            return BuildingPartError.NoValidSurfaces;
        }

        bool hasGround = false;
        bool hasRoof = false;
        int wallCount = 0;

        foreach (var surface in surfaces)
        {
            switch (surface.SurfaceType)
            {
                case SurfaceType.Ground:
                    hasGround = true;
                    break;
                case SurfaceType.Roof:
                    hasRoof = true;
                    break;
                case SurfaceType.Wall:
                    wallCount++;
                    break;
            }
        }

        var buildingPartErrors = BuildingPartError.None;
        if (!hasGround)
        {
            buildingPartErrors |= BuildingPartError.MissingGroundSurface;
        }
        if (!hasRoof)
        {
            buildingPartErrors |= BuildingPartError.MissingRoofSurface;
        }
        if (wallCount < 3)
        {
            buildingPartErrors |= BuildingPartError.TooFewWallSurfaces;
        }

        return buildingPartErrors;
    }

    /// <summary>Liest ein <c>bldg:BuildingPart</c>-Element (Kindelement innerhalb <c>consistsOfBuildingPart</c>) ein.</summary>
    private static BuildingPart ReadBuildingPart(in Precision precision,
        XElement partElem, string buildingId, XNamespace nsBldg, XNamespace nsGml, XNamespace nsGen)
    {
        string partId = partElem.Attribute(nsGml + "id")?.Value?.Trim() ?? string.Empty;

        var buildingParterrors = BuildingPartError.None;
        var buildingPartCorrections = BuildingPartCorrection.None;

        if (string.IsNullOrEmpty(partId))
        {
            partId = Guid.NewGuid().ToString();
            buildingPartCorrections |= BuildingPartCorrection.MissingGmlId;
        }

        var attributes = ReadAttributes(partElem, nsGen);
        var points = new List<Vector256<double>>();
        var surfacePolygonIndices = new List<int>() { 0 };
        var polygonRingIndices = new List<int>() { 0 };
        var ringPointIndices = new List<int>() { 0 };
        var surfaces = ReadSurfaces(precision, partElem, nsBldg, nsGml, nsGen,
            points, surfacePolygonIndices, polygonRingIndices, ringPointIndices,
            out var min, out var max);

        return GetBuildingPart(buildingId, partId, attributes, buildingParterrors, buildingPartCorrections, surfaces,
            points, surfacePolygonIndices, polygonRingIndices, ringPointIndices,
            min, max);
    }

    /// <summary>
    /// Liest alle <c>boundedBy</c>-Flächen (Ground/Wall/Roof) eines Gebäude(teil)s ein.
    /// <paramref name="min"/>/<paramref name="max"/> werden dabei über alle geparsten Ringpunkte
    /// hinweg mitgeführt (siehe <see cref="LinearRing.ParsePosList"/>) und ergeben die
    /// Bounding-Box, die später als Anchor für die numerisch stabilisierte Weiterverarbeitung dient.
    /// </summary>
    private static Surface[] ReadSurfaces(in Precision precision,
        XElement parent, XNamespace nsBldg, XNamespace nsGml, XNamespace nsGen,
        List<Vector256<double>> points,
        List<int> surfacePolygonIndices,
        List<int> polygonRingIndices,
        List<int> ringPointIndices,
        out Vector256<double> min, out Vector256<double> max)
    {
        var surfaces = new List<Surface>(4);
        min = Vector256.Create(double.MaxValue);
        max = Vector256.Create(double.MinValue);

        foreach (var bounded in parent.Elements(nsBldg + "boundedBy"))
        {
            var surfaceElem = bounded.Elements().FirstOrDefault(e =>
                e.Name == nsBldg + "GroundSurface" ||
                e.Name == nsBldg + "WallSurface" ||
                e.Name == nsBldg + "RoofSurface");

            if (surfaceElem == null) continue;

            var surfaceType = surfaceElem.Name == nsBldg + "GroundSurface" ? SurfaceType.Ground
                            : surfaceElem.Name == nsBldg + "RoofSurface" ? SurfaceType.Roof
                                                                            : SurfaceType.Wall;

            string? surfaceId = surfaceElem.Attribute(nsGml + "id")?.Value;
            var surfaceError = SurfaceError.None;
            var surfaceCorrections = SurfaceCorrection.None;
            var attributes = ReadAttributes(surfaceElem, nsGen);
            var polygons = new List<Polygon>(4);

            foreach (var pElem in surfaceElem.Descendants(nsGml + "Polygon"))
            {
                var polyError = PolygonError.None;
                string? polyId = pElem.Attribute(nsGml + "id")?.Value;
                var rings = new List<LinearRing>(4);

                // --- Exterior Ring (Index 0) ---
                var exteriorPosList = pElem
                    .Descendants(nsGml + "exterior")
                    .SelectMany(e => e.Descendants(nsGml + "LinearRing"))
                    .Select(lr => lr.Element(nsGml + "posList")?.Value)
                    .FirstOrDefault(v => v != null);

                var linearRingError = LinearRingError.InvalidPosList;
                if (!string.IsNullOrWhiteSpace(exteriorPosList)
                    && LinearRing.ParsePosList(precision, exteriorPosList,
                    points, out linearRingError, out var linearRingCorrection,
                    ref min, ref max))
                {
                    rings.Add(new LinearRing(LinearRingError.None, linearRingCorrection, exteriorPosList!.Trim()));
                }
                else
                {
                    polyError |= PolygonError.MissingExteriorRing;
                    rings.Add(new LinearRing(LinearRingError.InvalidPosList, LinearRingCorrection.None, null));
                }
                ringPointIndices.Add(points.Count);

                // --- Interior Rings (Index 1..n) ---
                foreach (var posList in pElem
                    .Descendants(nsGml + "interior")
                    .SelectMany(i => i.Descendants(nsGml + "LinearRing"))
                    .Select(lr => lr.Element(nsGml + "posList")?.Value))
                {
                    if (!string.IsNullOrWhiteSpace(posList) && LinearRing.ParsePosList(precision, posList,
                        points, out linearRingError, out linearRingCorrection,
                        ref min, ref max))
                    {
                        rings.Add(new LinearRing(LinearRingError.None, linearRingCorrection, posList!.Trim()));
                    }
                    else
                    {
                        rings.Add(new LinearRing(LinearRingError.InvalidPosList, LinearRingCorrection.None, null));
                    }
                    ringPointIndices.Add(points.Count);
                }

                var polgonCorrection = PolygonCorrection.None;
                if (string.IsNullOrEmpty(polyId))
                {
                    polyId = Guid.NewGuid().ToString();
                    polgonCorrection |= PolygonCorrection.MissingGmlId;
                }
                polygonRingIndices.Add(ringPointIndices.Count);
                polygons.Add(new Polygon(
                    GmlId: polyId!,
                    PolygonErrors: polyError,
                    PolygonCorrections: polgonCorrection,
                    LinearRings: [.. rings]));
            }

            if (polygons.Count == 0)
                surfaceError |= SurfaceError.NoValidPolygons;

            if (string.IsNullOrEmpty(surfaceId))
            {
                surfaceId = Guid.NewGuid().ToString();
                surfaceCorrections |= SurfaceCorrection.MissingGmlId;
            }

            surfacePolygonIndices.Add(polygonRingIndices.Count);
            surfaces.Add(new Surface(
                SurfaceType: surfaceType,
                GmlId: surfaceId!,
                Attributes: attributes,
                SurfaceErrors: surfaceError,
                SurfaceCorrections: surfaceCorrections,
                Polygons: [.. polygons]));
        }
        return [.. surfaces];
    }

    #endregion

    #region Helpers

    /// <summary>Liest die generischen <c>gen:stringAttribute</c>-Kindelemente (Name/Wert-Paare) eines Elements ein.</summary>
    private static Dictionary<string, string> ReadAttributes(XElement elem, XNamespace nsGen)
    {
        var attrs = new Dictionary<string, string>();
        foreach (var sa in elem.Elements(nsGen + "stringAttribute"))
        {
            var name = sa.Attribute("name")?.Value;
            var value = sa.Element(nsGen + "value");
            if (!string.IsNullOrEmpty(name) && value != null)
                attrs[name] = value.Value.Trim();
        }
        return attrs;
    }

    #endregion

}
using System.Globalization;
using System.Text;

namespace CityGmlHealer.Tests;

internal static class TestData
{
    public static string CityModel(params string[] buildings)
        => $$"""
        <?xml version="1.0" encoding="utf-8"?>
        <core:CityModel xmlns:core="http://www.opengis.net/citygml/1.0"
                        xmlns:bldg="http://www.opengis.net/citygml/building/1.0"
                        xmlns:gen="http://www.opengis.net/citygml/generics/1.0"
                        xmlns:gml="http://www.opengis.net/gml">
        {{string.Join(Environment.NewLine, buildings)}}
        </core:CityModel>
        """;

    public static string Building(string id, string body, params string[] functions)
    {
        var functionXml = new StringBuilder();
        foreach (string function in functions)
            functionXml.Append(CultureInfo.InvariantCulture,
                $"<bldg:function>{function}</bldg:function>");
        return $$"""
          <core:cityObjectMember>
            <bldg:Building gml:id="{{id}}">
              <gen:stringAttribute name="building-class"><gen:value> test-building </gen:value></gen:stringAttribute>
              {{functionXml}}
              {{body}}
            </bldg:Building>
          </core:cityObjectMember>
        """;
    }

    public static string BuildingPart(string body, string? id = null)
        => $$"""
        <bldg:consistsOfBuildingPart>
          <bldg:BuildingPart{{(id is null ? string.Empty : $" gml:id=\"{id}\"")}}>
            <gen:stringAttribute name="part-class"><gen:value> test-part </gen:value></gen:stringAttribute>
            {{body}}
          </bldg:BuildingPart>
        </bldg:consistsOfBuildingPart>
        """;

    public static string Surface(string type, string id, string exterior,
        params string[] interiors)
    {
        var holes = new StringBuilder();
        foreach (string interior in interiors)
            holes.Append(CultureInfo.InvariantCulture, $$"""
                <gml:interior><gml:LinearRing><gml:posList>{{interior}}</gml:posList></gml:LinearRing></gml:interior>
                """);
        return $$"""
        <bldg:boundedBy>
          <bldg:{{type}} gml:id="{{id}}">
            <gen:stringAttribute name="surface-class"><gen:value> {{type}}-attribute </gen:value></gen:stringAttribute>
            <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>
              <gml:Polygon gml:id="{{id}}_polygon">
                <gml:exterior><gml:LinearRing><gml:posList>{{exterior}}</gml:posList></gml:LinearRing></gml:exterior>
                {{holes}}
              </gml:Polygon>
            </gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
          </bldg:{{type}}>
        </bldg:boundedBy>
        """;
    }

    public static string SurfaceWithAttribute(string type, string id, string exterior,
        string attribute, params string[] interiors)
        => Surface(type, id, exterior, interiors).Replace(
            $"{type}-attribute", attribute, StringComparison.Ordinal);

    public static string ClosedBoxWithSplitAttributedSouthWallGeometry()
        => string.Concat(
            Surface("GroundSurface", "ground", "0 0 0 0 10 0 10 10 0 10 0 0 0 0 0"),
            Surface("RoofSurface", "roof", "0 0 10 10 0 10 10 10 10 0 10 10 0 0 10"),
            SurfaceWithAttribute("WallSurface", "south-left",
                "0 0 0 5 0 0 5 0 10 0 0 10 0 0 0", "keep-left"),
            SurfaceWithAttribute("WallSurface", "south-right",
                "5 0 0 10 0 0 10 0 10 5 0 10 5 0 0", "discard-right"),
            Surface("WallSurface", "east", "10 0 0 10 10 0 10 10 10 10 0 10 10 0 0"),
            Surface("WallSurface", "north", "10 10 0 0 10 0 0 10 10 10 10 10 10 10 0"),
            Surface("WallSurface", "west", "0 10 0 0 0 0 0 0 10 0 10 10 0 10 0"));

    public static string ValidFiveSurfaceGeometry()
        => string.Concat(
            Surface("GroundSurface", "ground", "0 0 0 10 0 0 10 10 0 0 10 0 0 0 0"),
            Surface("RoofSurface", "roof", "0 0 10 0 10 10 10 10 10 10 0 10 0 0 10",
                "2 2 10 8 2 10 8 8 10 2 8 10 2 2 10"),
            Surface("WallSurface", "wall-1", "0 0 0 0 0 10 10 0 10 10 0 0 0 0 0"),
            Surface("WallSurface", "wall-2", "10 0 0 10 0 10 10 10 10 10 10 0 10 0 0"),
            Surface("WallSurface", "wall-3", "10 10 0 10 10 10 0 10 10 0 10 0 10 10 0"));

    public static string ClosedBoxWithCollinearEdgeGeometry()
        => string.Concat(
            Surface("GroundSurface", "ground", "0 0 0 0 10 0 10 10 0 10 0 0 0 0 0"),
            Surface("RoofSurface", "roof", "0 0 10 10 0 10 10 10 10 0 10 10 0 0 10"),
            Surface("WallSurface", "south",
                "0 0 0 10 0 0 10 0 10 0 0 10 0 0 5 0 0 0"),
            Surface("WallSurface", "east", "10 0 0 10 10 0 10 10 10 10 0 10 10 0 0"),
            Surface("WallSurface", "north", "10 10 0 0 10 0 0 10 10 10 10 10 10 10 0"),
            Surface("WallSurface", "west",
                "0 10 0 0 0 0 0 0 5 0 0 10 0 10 10 0 10 0"));

    /// <summary>
    /// Satteldach-Solid: zwei Roof-Flächen teilen die Firstkante, sind aber nicht koplanar
    /// (wie DESNALK0pF001iSj). SurfaceMerge darf sie nicht verschmelzen.
    /// </summary>
    public static string ClosedGableWithTwoRoofPlanesGeometry()
        => string.Concat(
            Surface("GroundSurface", "ground",
                "0 0 0 10 0 0 10 6 0 0 6 0 0 0 0"),
            Surface("WallSurface", "south",
                "0 0 0 10 0 0 10 0 5 0 0 5 0 0 0"),
            Surface("WallSurface", "north",
                "10 6 0 0 6 0 0 6 5 10 6 5 10 6 0"),
            Surface("WallSurface", "west",
                "0 0 0 0 0 5 0 3 8 0 6 5 0 6 0 0 0 0"),
            Surface("WallSurface", "east",
                "10 0 0 10 6 0 10 6 5 10 3 8 10 0 5 10 0 0"),
            Surface("RoofSurface", "roof-south",
                "0 0 5 10 0 5 10 3 8 0 3 8 0 0 5"),
            Surface("RoofSurface", "roof-north",
                "0 6 5 0 3 8 10 3 8 10 6 5 0 6 5"));


    public static string OversizedClosedBoxGeometry()
    {
        const string w = "200000000";
        return string.Concat(
            Surface("GroundSurface", "ground", $"0 0 0 0 10 0 {w} 10 0 {w} 0 0 0 0 0"),
            Surface("RoofSurface", "roof", $"0 0 10 {w} 0 10 {w} 10 10 0 10 10 0 0 10"),
            Surface("WallSurface", "south", $"0 0 0 {w} 0 0 {w} 0 10 0 0 10 0 0 0"),
            Surface("WallSurface", "east", $"{w} 0 0 {w} 10 0 {w} 10 10 {w} 0 10 {w} 0 0"),
            Surface("WallSurface", "north", $"{w} 10 0 0 10 0 0 10 10 {w} 10 10 {w} 10 0"),
            Surface("WallSurface", "west", "0 10 0 0 0 0 0 0 10 0 10 10 0 10 0"));
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "CityGmlHealer.Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Write(string name, string content)
    {
        string path = System.IO.Path.Combine(Path, name);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    public void Dispose()
    {
        if (!Directory.Exists(Path)) return;
        string fullPath = System.IO.Path.GetFullPath(Path);
        string tempPath = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
        if (!fullPath.StartsWith(tempPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to remove non-temporary path: {fullPath}");
        Directory.Delete(fullPath, recursive: true);
    }
}

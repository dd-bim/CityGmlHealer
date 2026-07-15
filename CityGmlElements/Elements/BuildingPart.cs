using CityGmlElements.Quality;

using System.Runtime.Intrinsics;

namespace CityGmlElements.Elements;

public sealed record BuildingPart(string BuildingGmlId, string? PartGmlId,
    Dictionary<string, string> Attributes, QualityResult Quality,
    Vector256<double> Anchor, Vector256<double> Min, Vector256<double> Max, Vector256<double>[] Points,
    int[] SurfacePolygonIndices, int[] PolygonRingIndices, int[] RingPointIndices,
    Surface[] Surfaces)
{
    public bool IsValid => Quality.IsValid;

    public bool HasValidLayout()
    {
        if (SurfacePolygonIndices.Length != Surfaces.Length + 1 || SurfacePolygonIndices[0] != 0)
            return false;
        int polygonCount = Surfaces.Sum(static surface => surface.Polygons.Length);
        if (SurfacePolygonIndices[^1] != polygonCount || PolygonRingIndices.Length != polygonCount + 1
            || PolygonRingIndices[0] != 0)
            return false;
        int ringCount = Surfaces.Sum(static surface => surface.Polygons.Sum(static polygon => polygon.LinearRings.Length));
        return PolygonRingIndices[^1] == ringCount && RingPointIndices.Length == ringCount + 1
            && RingPointIndices[0] == 0 && RingPointIndices[^1] == Points.Length
            && IsMonotonic(SurfacePolygonIndices) && IsMonotonic(PolygonRingIndices) && IsMonotonic(RingPointIndices);
    }

    private static bool IsMonotonic(int[] values)
    {
        for (int i = 1; i < values.Length; i++)
            if (values[i] < values[i - 1]) return false;
        return true;
    }

    public bool WriteObj(string? directoryPath = null, string? suffix = null,
        bool ensureDirectoryExists = true)
    {
        bool hasValidLayout = HasValidLayout();
        string id = $"{BuildingGmlId}{(string.IsNullOrEmpty(PartGmlId) ? "" : $"_{PartGmlId}")}";
        string filename = $"{id}{(string.IsNullOrEmpty(suffix) ? "_buildingPart" : $"_{suffix}")}.obj";
        string filePath = string.IsNullOrEmpty(directoryPath) ? filename : Path.Combine(directoryPath, filename);
        string? directory = Path.GetDirectoryName(filePath);
        if (ensureDirectoryExists && !string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
        writer.WriteLine("# CityGmlHealer OBJ export");
        writer.WriteLine($"o {id}");
        if (Points.Length == 0) writer.WriteLine("# No source vertices are available.");
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Span<char> numberBuffer = stackalloc char[32];
        foreach (var relative in Points)
        {
            var point = relative + Anchor;
            writer.Write("v ");
            WriteDouble(writer, point[0], culture, numberBuffer);
            writer.Write(' ');
            WriteDouble(writer, point[1], culture, numberBuffer);
            writer.Write(' ');
            WriteDouble(writer, point[2], culture, numberBuffer);
            writer.WriteLine();
        }

        if (!hasValidLayout)
        {
            writer.WriteLine("# The geometry layout is invalid; faces were omitted.");
            return true;
        }

        int globalPolygon = 0;
        foreach (var surface in Surfaces)
        {
            foreach (var polygon in surface.Polygons)
            {
                if (polygon.Quality.IsValid && polygon.LinearRings.Length > 0 && polygon.LinearRings[0].Quality.IsValid)
                {
                    int ring = PolygonRingIndices[globalPolygon];
                    int start = RingPointIndices[ring];
                    int end = RingPointIndices[ring + 1];
                    writer.WriteLine($"g {surface.SurfaceType}_{polygon.GmlId}");
                    writer.Write("f");
                    for (int point = start; point < end; point++)
                    {
                        writer.Write(' ');
                        if (!(point + 1).TryFormat(numberBuffer, out int charsWritten,
                            provider: culture))
                            throw new InvalidOperationException("The OBJ vertex index exceeds the formatting buffer.");
                        writer.Write(numberBuffer[..charsWritten]);
                    }
                    writer.WriteLine();
                }
                globalPolygon++;
            }
        }
        return true;

        static void WriteDouble(StreamWriter target, double value,
            IFormatProvider formatProvider, Span<char> buffer)
        {
            if (!value.TryFormat(buffer, out int charsWritten, "R", formatProvider))
                throw new InvalidOperationException("The OBJ coordinate exceeds the formatting buffer.");
            target.Write(buffer[..charsWritten]);
        }
    }
}

using CityGmlElements.Quality;

using System.Runtime.Intrinsics;

namespace CityGmlElements.Elements;

public sealed record BuildingPart(string BuildingGmlId, string? PartGmlId,
    Dictionary<string, string> Attributes, QualityResult Quality,
    Vector256<double> Anchor, Vector256<double> Min, Vector256<double> Max,
    ReadOnlyMemory<Vector256<double>> Points,
    int[] SurfaceGeometryIndices, int[] GeometryPosListIndices, int[] PosListPointIndices,
    Surface[] Surfaces)
{
    public bool IsValid => Quality.IsValid;

    public bool HasValidLayout()
    {
        if (SurfaceGeometryIndices.Length != Surfaces.Length + 1 || SurfaceGeometryIndices[0] != 0
            || GeometryPosListIndices.Length != SurfaceGeometryIndices[^1] + 1
            || GeometryPosListIndices[0] != 0)
            return false;
        int geometryCount = Surfaces.Sum(static surface => surface.Geometries.Count);
        int posListCount = Surfaces.Sum(static surface => surface.Geometries.Sum(static geometry => geometry.PosLists.Length));
        return SurfaceGeometryIndices[^1] == geometryCount
            && GeometryPosListIndices[^1] == posListCount && PosListPointIndices.Length == posListCount + 1
            && PosListPointIndices[0] == 0 && PosListPointIndices[^1] == Points.Length
            && IsMonotonic(SurfaceGeometryIndices) && IsMonotonic(GeometryPosListIndices)
            && IsMonotonic(PosListPointIndices);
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
        foreach (var relative in Points.Span)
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

        int globalPosList = 0;
        foreach (var (surface, geometry) in SurfaceExtensions.EnumerateSurfacesAndGeometries(Surfaces))
        {
                if (geometry.Quality.IsValid && geometry.PosLists.Length > 0 && geometry.PosLists[0].Quality.IsValid)
                {
                    if (geometry.GeometryType == GeometryType.TriangulatedSurface)
                    {
                        // Jede PosList ist ein eigenes Dreieck -- eine eigene Face-Gruppe je PosList.
                        for (int localPosList = 0; localPosList < geometry.PosLists.Length; localPosList++)
                            if (geometry.PosLists[localPosList].Quality.IsValid)
                                WriteFace($"{surface.SurfaceType}_{geometry.GmlId}__triangle_{localPosList + 1}",
                                    globalPosList + localPosList, numberBuffer);
                    }
                    else
                    {
                        // Nur der Außenring (PosList 0) wird als Face geschrieben; OBJ kennt keine Löcher.
                        WriteFace($"{surface.SurfaceType}_{geometry.GmlId}", globalPosList, numberBuffer);
                    }
                }
                globalPosList += geometry.PosLists.Length;
        }
        return true;

        void WriteFace(string groupName, int posList, Span<char> buffer)
        {
            int start = PosListPointIndices[posList];
            int end = PosListPointIndices[posList + 1];
            writer.WriteLine($"g {groupName}");
            writer.Write("f");
            for (int point = start; point < end; point++)
            {
                writer.Write(' ');
                if (!(point + 1).TryFormat(buffer, out int charsWritten,
                    provider: culture))
                    throw new InvalidOperationException("The OBJ vertex index exceeds the formatting buffer.");
                writer.Write(buffer[..charsWritten]);
            }
            writer.WriteLine();
        }

        static void WriteDouble(StreamWriter target, double value,
            IFormatProvider formatProvider, Span<char> buffer)
        {
            if (!value.TryFormat(buffer, out int charsWritten, "R", formatProvider))
                throw new InvalidOperationException("The OBJ coordinate exceeds the formatting buffer.");
            target.Write(buffer[..charsWritten]);
        }
    }
}

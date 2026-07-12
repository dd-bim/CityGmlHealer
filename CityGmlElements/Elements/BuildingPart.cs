using CityGmlElements.Corrections;
using CityGmlElements.Errors;

using System.Runtime.Intrinsics;

namespace CityGmlElements.Elements;

/// <summary>
/// Represents a building part together with its surfaces, bounds, and validation state.
/// </summary>
public sealed record BuildingPart(string BuildingGmlId, string? PartGmlId,
    Dictionary<string, string> Attributes,
    BuildingPartError BuildingPartErrors,
    BuildingPartCorrection BuildingPartCorrections,
    Vector256<double> Min,
    Vector256<double> Max,
    Vector256<double>[] Points,
    int[] SurfacePolygonIndices,
    int[] PolygonRingIndices,
    int[] RingPointIndices,
    Surface[] Surfaces)
{
    /// <summary>
    /// Exports the valid part geometry as a Wavefront OBJ file for debugging or inspection.
    /// </summary>
    /// <param name="directoryPath">Optional output directory.</param>
    /// <param name="suffix">Optional filename suffix.</param>
    /// <returns><c>true</c> when at least one valid face was exported.</returns>
    public bool WriteObj(string? directoryPath = null, string? suffix = null)
    {
        if (Surfaces.Length == 0) return false;
        if (RingPointIndices.Length == 0) return false;

        string id = $"{BuildingGmlId}{(string.IsNullOrEmpty(PartGmlId) ? "" : $"_{PartGmlId}")}";
        var filename = $"{id}{(string.IsNullOrEmpty(suffix) ? "_buildingPart" : $"_{suffix}")}.obj";
        var filePath = string.IsNullOrEmpty(directoryPath) ? filename : Path.Combine(directoryPath, filename);

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
        writer.WriteLine("# SolidBuilder OBJ export");
        writer.WriteLine($"o {id}");

        var anchor = Min + ((Max - Min) / Vector256.Create(2.0, 2.0, 2.0, 0.0));
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        for (int i = 0; i < Points.Length; i++)
        {
            var p = Points[i] - anchor;
            writer.Write("v ");
            writer.Write(p[0].ToString(culture));
            writer.Write(' ');
            writer.Write(p[1].ToString(culture));
            writer.Write(' ');
            writer.WriteLine(p[2].ToString(culture));
        }
        for (int si = 0; si < Surfaces.Length; si++)
        {
            Surface? surface = Surfaces[si];
            if (surface.SurfaceErrors != SurfaceError.None)
                continue;
            int polyStart = SurfacePolygonIndices[si];
            int polyEnd = SurfacePolygonIndices[si + 1];
            for (int pi = 0; pi < surface.Polygons.Length; pi++)
            {
                Polygon? polygon = surface.Polygons[pi];
                if (polygon.PolygonErrors != PolygonError.None)
                    continue;
                if (polygon.LinearRings.Length == 0 || polygon.LinearRings[0].LinearRingErrors != LinearRingError.None)
                    continue;
                int ringStart = PolygonRingIndices[polyStart + pi];
                int offset = RingPointIndices[ringStart];
                int n = RingPointIndices[ringStart + 1] - offset;
                writer.WriteLine();
                writer.WriteLine($"g {surface.SurfaceType}_{polygon.GmlId}");
                writer.Write("f");
                for (int p = 0; p < n; p++)
                {
                    writer.Write(' ');
                    writer.Write(offset + p);
                }
                writer.WriteLine();
            }
        }

        return true;
    }

}
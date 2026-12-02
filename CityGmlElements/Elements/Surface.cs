using CityGmlElements.Quality;

namespace CityGmlElements.Elements;

public sealed record Surface(SurfaceType SurfaceType, string GmlId,
    Dictionary<string, string> Attributes, QualityResult Quality, List<SurfaceGeometry> Geometries)
{
    [Obsolete("Careful: This property is only for compatibility reasons as it only returns the first Geometry entry. Use the Geometries property for accessing all geometries.")]
    public SurfaceGeometry Geometry => Geometries[0];
}

public static class SurfaceExtensions
{
    public static IEnumerable<(Surface Surface, SurfaceGeometry Geometry)>
        EnumerateSurfacesAndGeometries(this IEnumerable<Surface> surfaces)
    {
        foreach (var surface in surfaces)
        {
            foreach (var geometry in surface.Geometries)
            {
                yield return (surface, geometry);
            }
        }
    }

    public static IEnumerable<(Surface Surface, int SurfaceIdx, SurfaceGeometry Geometry, int GeometryIdx)>
        EnumerateSurfacesIdxAndGeometriesIdx(this IEnumerable<Surface> surfaces)
    {
        int geometryIndex = 0;
        int surfaceIndex = 0;
        foreach (var surface in surfaces)
        {
            geometryIndex = 0;
            foreach (var geometry in surface.Geometries)
            {
                yield return (surface, surfaceIndex, geometry, geometryIndex++);
            }
            surfaceIndex++;
        }
    }
}


using CityGMLBuildingPartHealer.Topology2D;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{
    /// <summary>
    /// Builds a new healed <see cref="BuildingPart"/> from the current solid state.
    /// All healed and newly created surfaces carry their full geometry; old surfaces are only
    /// passed through completely when they stayed unchanged, otherwise only their
    /// <see cref="SurfaceError"/> together with empty geometry data is emitted.
    /// </summary>
    /// <returns><c>true</c> when the healed building part could be constructed;
    /// otherwise <paramref name="healedBuildingPart"/> contains the original part.</returns>
    internal bool TryCreateHealedBuildingPart(BuildingPart buildingPart, out BuildingPart healedBuildingPart)
    {
        healedBuildingPart = buildingPart;

        var surfaces = new List<Surface>(SurfaceAttributes.Count + InvalidSurfaces.Count);
        var points3d = CollectionsMarshal.AsSpan(Points);
        // Alte Surfaces, die nicht in die Heilung eingegangen sind: unverändert übernommene
        // stehen hier komplett, beim Aufbau verworfene bereits nur mit SurfaceError und leeren Daten
        surfaces.AddRange(InvalidSurfaces);
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);

        for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
        {
            if (SurfaceErrors[surfaceIndex] != SurfaceError.None)
            {
                // Beim Heilen veränderte/entfernte alte Surfaces: nur SurfaceError und leere Daten
                surfaces.Add(new Surface(
                    SurfaceTypes[surfaceIndex],
                    SurfaceGmlIds[surfaceIndex],
                    SurfaceAttributes[surfaceIndex],
                    SurfaceErrors[surfaceIndex],
                    SurfaceCorrections[surfaceIndex],
                    [],
                    -1,
                    -1));
                continue;
            }

            if (!SurfaceCheck.GetTriangles(SurfaceGmlIds[surfaceIndex], Precision, SurfacePlanes[surfaceIndex],
                    SurfaceContours[surfaceIndex], points3d, out int[] triangles))
            {
                Errors |= BuildingPartError.HealingFailed;
                return false;
            }
            SurfaceTriangleIndices[surfaceIndex] = triangles;
            if (!TryCreateHealedSurface(surfaceIndex, out var surface, ref min, ref max))
            {
                Errors |= BuildingPartError.HealingFailed;
                return false;
            }
            surfaces.Add(surface);
        }

        healedBuildingPart = new BuildingPart(
            BuildingGmlId,
            GmlId,
            buildingPart.Attributes,
            Errors,
            buildingPart.BuildingPartCorrections | BuildingPartCorrection.SurfacesChanged,
            -1,
            -1,
            -1,
            min + Anchor,
            max + Anchor,
            [.. surfaces]);

        return true;
    }

    private bool TryCreateHealedSurface(int surfaceIndex, out Surface surface, ref Vector256<double> min, ref Vector256<double> max)
    {
        if ((SurfaceErrors[surfaceIndex] != SurfaceError.None))
        {
            surface = CreateInvalidSurface(surfaceIndex, SurfaceErrors[surfaceIndex]);
            return true;
        }
        var polygons = new List<Polygon>(1);
        if (!TryCreateHealedSurfacePolygon(surfaceIndex, polygons, ref min, ref max))
        {
            surface = CreateInvalidSurface(surfaceIndex, SurfaceErrors[surfaceIndex] | SurfaceError.InvalidTopology);
            return true;
        }

        surface = new Surface(
            SurfaceTypes[surfaceIndex],
            SurfaceGmlIds[surfaceIndex],
            SurfaceAttributes[surfaceIndex],
            SurfaceErrors[surfaceIndex],
            SurfaceCorrections[surfaceIndex] | SurfaceCorrection.PolygonsChanged,
            [.. polygons],
            -1,
            -1);
        return true;
    }

    private bool TryCreateHealedSurfacePolygon(int surfaceIndex, List<Polygon> polygons,
        ref Vector256<double> min,
        ref Vector256<double> max)
    {
        var triangles = SurfaceTriangleIndices[surfaceIndex];
        if (triangles == null)
            return false;

        if (TriangleMeshSurfaces.Contains(surfaceIndex))
        {
            return TryCreateTrianglePolygons(surfaceIndex, polygons, triangles, ref min, ref max);
        }

        if (!SurfaceContours[surfaceIndex].GetSurfacePolygon(CollectionsMarshal.AsSpan(Points), SurfacePlanes[surfaceIndex].Normal, out int[] ringPointIndices, out int[] ringOffsets))
        {
            return false;
        }

        var linearRings = new List<LinearRing>(ringOffsets.Length - 1);
        var indices = ringPointIndices.AsSpan();
        for (int i = 0; i < ringOffsets.Length - 1; i++)
        {
            int start = ringOffsets[i];
            int end = ringOffsets[i + 1];
            var ring = indices[start..end];
            if (ring.Length < 3)
            {
                return false;
            }

            var points = GetRingPoints(ring, ref min, ref max);
            var posList = GetRingPosList(Precision, points);
            linearRings.Add(new LinearRing(LinearRingError.None, LinearRingCorrection.CoordinatesChanged, posList, []));
        }

        polygons.Add(new Polygon(
            GetPolygonGmlId(surfaceIndex, polygons.Count),
            PolygonError.None,
            PolygonCorrection.NewPolygon | PolygonCorrection.RingsChanged,
            [.. linearRings],
            -1));
        return true;
    }

    private bool TryCreateTrianglePolygons(int surfaceIndex, List<Polygon> polygons,
        ReadOnlySpan<int> triangles,
        ref Vector256<double> min,
        ref Vector256<double> max)
    {
        var points3d = CollectionsMarshal.AsSpan(Points);
        for(int i = 0; i < triangles.Length; i+=3)
        {
            var p0 = points3d[triangles[i + 0]];
            var p1 = points3d[triangles[i + 1]];
            var p2 = points3d[triangles[i + 2]];
            min = Vector256.Min(min, p0);
            min = Vector256.Min(min, p1);
            min = Vector256.Min(min, p2);
            max = Vector256.Max(max, p0);
            max = Vector256.Max(max, p1);
            max = Vector256.Max(max, p2);
            var points = new[]
            {
                p0 + Anchor,
                p1 + Anchor,
                p2 + Anchor
            };
            polygons.Add(new Polygon(
                GetPolygonGmlId(surfaceIndex, polygons.Count),
                PolygonError.None,
                PolygonCorrection.NewPolygon,
                [new LinearRing(LinearRingError.None,
                LinearRingCorrection.NewLinearRing | LinearRingCorrection.CoordinatesChanged,
                GetRingPosList(Precision, points), [])],
                3));
        }

        return polygons.Count > 0;
    }

    private Vector256<double>[] GetRingPoints(ReadOnlySpan<int> ring,
        ref Vector256<double> min,
        ref Vector256<double> max)
    {
        var points = new Vector256<double>[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            var p = Points[ring[i]];
            min = Vector256.Min(min, p);
            max = Vector256.Max(max, p);
            points[i] = p + Anchor;
        }

        return points;
    }

    private static string? GetRingPosList(in Precision precision, ReadOnlySpan<Vector256<double>> points)
    {
        if (points.IsEmpty) return null;
        var sb = new StringBuilder(points.Length * 32);
        string first = precision.FormatXYZ(points[0]);
        sb.Append(first).Append(' ');
        for (int i = 1; i < points.Length; i++)
        {
            var p = points[i];
            sb.Append(precision.FormatXYZ(p)).Append(' ');
        }
        sb.Append(first);
        return sb.ToString();
    }

    private Surface CreateInvalidSurface(int surfaceIndex, SurfaceError surfaceError)
    {
        return new Surface(
            SurfaceTypes[surfaceIndex],
            SurfaceGmlIds[surfaceIndex],
            SurfaceAttributes[surfaceIndex],
            surfaceError,
            SurfaceCorrection.HasInvalidPolygons,
            [],
            0,
            0);
    }

    private string GetPolygonGmlId(int surfaceIndex, int polygonIndex)
    {
        var surfaceGmlId = SurfaceGmlIds[surfaceIndex];
        return surfaceGmlId.StartsWith("Face") 
            ? $"Poly{surfaceGmlId[4..]}_{polygonIndex}" 
            : $"Poly_{surfaceGmlId}_{polygonIndex}";
    }
}

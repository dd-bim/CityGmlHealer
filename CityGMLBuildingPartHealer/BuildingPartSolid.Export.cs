using CityGMLBuildingPartHealer.Topology2D;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;

using Microsoft.Data.Sqlite;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{
 




    private bool WriteHealedBuildingPartToSqlite(BuildingPart buildingPart, SqliteConnection connection)
    {
        try
        {
            // Construct the healed BuildingPart from current solid state
            var surfaces = new List<Surface>(SurfaceAttributes.Count + InvalidSurfaces.Count);
            var points3d = CollectionsMarshal.AsSpan(Points);
            surfaces.AddRange(InvalidSurfaces);
            var min = Vector256.Create(double.MaxValue);
            var max = Vector256.Create(double.MaxValue);
            bool failed = false;

            for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
            {
                if (SurfaceErrors[surfaceIndex] != SurfaceError.None)
                {
                    var s = new Surface(
                      SurfaceTypes[surfaceIndex],
                      SurfaceGmlIds[surfaceIndex],
                      SurfaceAttributes[surfaceIndex],
                      SurfaceErrors[surfaceIndex],
                      SurfaceCorrections[surfaceIndex],
                      [],
                      -1,
                      -1);
                    surfaces.Add(s);
                    continue;
                }


                if (!SurfaceCheck.GetTriangles(SurfaceGmlIds[surfaceIndex], Precision, SurfacePlanes[surfaceIndex],
                 SurfaceContours[surfaceIndex], points3d, out int[] triangles))
                {
                    failed = true;
                    Errors |= BuildingPartError.HealingFailed;
                    surfaces.Clear();
                    break;
                }
                SurfaceTriangleIndices[surfaceIndex] = triangles;
                if (!TryCreateHealedSurface(surfaceIndex, out var surface, ref min, ref max))
                {
                    failed = true;
                    Errors |= BuildingPartError.HealingFailed;
                    surfaces.Clear();
                    break;
                }
                surfaces.Add(surface);
            }

            var healedBuildingPart = new BuildingPart(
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

            // Write the healed BuildingPart to database
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO BuildingParts (PartIdGml, BuildingId, Attributes, IsValid, Log) VALUES (@pgml, @bid, @attr, @v, @log); SELECT last_insert_rowid()";
            var pPartGml = cmd.Parameters.Add("@pgml", SqliteType.Text);
            var pBuildingId = cmd.Parameters.Add("@bid", SqliteType.Integer);
            var pAttr = cmd.Parameters.Add("@attr", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pPartGml.Value = (object?)healedBuildingPart.PartGmlId ?? DBNull.Value;
            pBuildingId.Value = BuildingSqlId;
            pAttr.Value = SerializeAttributes(healedBuildingPart.Attributes);
            pV.Value = healedBuildingPart.BuildingPartErrors == BuildingPartError.None ? 1 : 0;
            pLog.Value = SerializeErrorCorrection(healedBuildingPart.BuildingPartErrors);

            object? result = cmd.ExecuteScalar();
            if (result == null)
                return false;

            int buildingPartSqlId = (int)(long)result;

            // Write all surfaces
            for (int surfaceIndex = 0; surfaceIndex < healedBuildingPart.Surfaces.Length; surfaceIndex++)
            {
                if (!WriteSurfaceToSqlite(healedBuildingPart.Surfaces[surfaceIndex], buildingPartSqlId, connection))
                    return false;
            }

            return failed;
        }
        catch (Exception)
        {
            return false;
        }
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

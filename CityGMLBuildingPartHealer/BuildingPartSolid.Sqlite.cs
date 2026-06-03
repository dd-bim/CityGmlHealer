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
    private const string Schema = """
create table CityGmlFiles
(
    Id       integer not null
        constraint CityGmlFiles_pk
            primary key autoincrement,
    Filename TEXT    not null,
    IsValid INTEGER not null,
   "Log" TEXT not null
);

create table Buildings
(
    Id            integer not null
        constraint Buildings_pk
            primary key autoincrement,
    BuildingIdGml TEXT    not null,
    FileId        integer not null
        constraint BuildingParts_CityGmlFiles_Id_fk
            references CityGmlFiles,
    Attributes     TEXT,
    IsValid INTEGER not null,
    "Log" TEXT not null
);

create table BuildingParts
(
    Id            integer not null
        constraint BuildingParts_pk
            primary key autoincrement,
    PartIdGml     TEXT,
    BuildingId        integer not null
        constraint BuildingParts_Buildings_Id_fk
            references Buildings,
    Attributes     TEXT,
    IsValid INTEGER not null,
    "Log" TEXT not null
);

create table SurfaceTypes
(
    Id   integer not null
        constraint SurfaceTypes_pk
            primary key,
    Name TEXT    not null
        constraint SurfaceTypes_pk_2
            unique
);

create table Surfaces
(
    Id             integer not null
        constraint Surfaces_pk
            primary key autoincrement,
    SurfaceIdGml   TEXT,
    BuildingPartId integer not null
        constraint Surfaces_BuildingParts_Id_fk
            references BuildingParts,
    SurfaceTypeId  integer not null
        constraint Surfaces_SurfaceTypes_Id_fk
            references SurfaceTypes,
    Attributes     TEXT,
    IsValid INTEGER not null,
    "Log" TEXT not null
);

create table Polygons
(
    Id        integer not null
        constraint Polygons_pk
            primary key autoincrement,
    SurfaceId integer not null
        constraint Polygons_Surfaces_Id_fk
            references Surfaces,
    PolygonIdGml TEXT not null,
    IsValid INTEGER not null,
    "Log" TEXT not null
);

create table LinearRings
(
    PolygonId integer not null
        constraint LinearRings_Polygons_Id_fk
            references Polygons,
    RingIndex integer not null,
    PosList   TEXT    not null,
    IsValid INTEGER not null,
    "Log" TEXT not null,
    constraint LinearRings_pk
        primary key (PolygonId, RingIndex)
)
without rowid;
""";

    public static bool WriteToSqlite(string sqliteFilePath, out SqliteConnection connection)
    {
        connection = null!;

        try
        {
            if (File.Exists(sqliteFilePath))
                File.Delete(sqliteFilePath);

            connection = new SqliteConnection($"Data Source={sqliteFilePath}");
            connection.Open();

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = Schema;
                cmd.ExecuteNonQuery();
            }

            // Initialisiere die SurfaceTypes-Tabelle mit den Enum-Werten
            if (!InitializeSurfaceTypes(connection))
            {
                connection?.Dispose();
                connection = null!;
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            connection?.Dispose();
            connection = null!;
            return false;
        }
    }

    private static bool InitializeSurfaceTypes(SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO SurfaceTypes (Id, Name) VALUES (@id, @name)";
            var pId = cmd.Parameters.Add("@id", SqliteType.Integer);
            var pName = cmd.Parameters.Add("@name", SqliteType.Text);

            // Einfügen der SurfaceType Enum-Werte
            foreach (var surfaceType in Enum.GetValues<SurfaceType>())
            {
                pId.Value = (int)surfaceType;
                pName.Value = surfaceType.ToString();
                cmd.ExecuteNonQuery();
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool WriteToSqlite(SqliteConnection connection, CityGmlFile cityGmlFile, out int cityGmlFileSqlId)
    {
        cityGmlFileSqlId = -1;

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO CityGmlFiles (Filename, IsValid, Log) VALUES (@fn, @v, @log); SELECT last_insert_rowid()";
            var pFn = cmd.Parameters.Add("@fn", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pFn.Value = cityGmlFile.Filename;
            pV.Value = cityGmlFile.IsValid ? 1 : 0;
            pLog.Value = cityGmlFile.Log;

            object? result = cmd.ExecuteScalar();
            if (result == null)
                return false;

            cityGmlFileSqlId = (int)(long)result;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool WriteToSqlite(SqliteConnection connection, int cityGmlFileSqlId, Building building, out int buildingSqlId)
    {
        buildingSqlId = -1;

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO Buildings (BuildingIdGml, FileId, Attributes, IsValid, Log) VALUES (@gml, @fid, @attr, @v, @log); SELECT last_insert_rowid()";
            var pGml = cmd.Parameters.Add("@gml", SqliteType.Text);
            var pFid = cmd.Parameters.Add("@fid", SqliteType.Integer);
            var pAttr = cmd.Parameters.Add("@attr", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pGml.Value = building.GmlId;
            pFid.Value = cityGmlFileSqlId;
            pAttr.Value = SerializeAttributes(building.Attributes);
            pV.Value = building.IsValid ? 1 : 0;
            pLog.Value = building.Log;

            object? result = cmd.ExecuteScalar();
            if (result == null)
                return false;

            buildingSqlId = (int)(long)result;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool WriteToSqlite(SqliteConnection connection, int buildingSqlId, BuildingPart buildingPart)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO BuildingParts (PartIdGml, BuildingId, Attributes, IsValid, Log) VALUES (@pgml, @bid, @attr, @v, @log); SELECT last_insert_rowid()";
            var pPartGml = cmd.Parameters.Add("@pgml", SqliteType.Text);
            var pBuildingId = cmd.Parameters.Add("@bid", SqliteType.Integer);
            var pAttr = cmd.Parameters.Add("@attr", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pPartGml.Value = (object?)buildingPart.PartGmlId ?? DBNull.Value;
            pBuildingId.Value = buildingSqlId;
            pAttr.Value = SerializeAttributes(buildingPart.Attributes);
            pV.Value = buildingPart.BuildingPartErrors == BuildingPartError.None ? 1 : 0;
            pLog.Value = SerializeErrorCorrection(buildingPart.BuildingPartErrors);

            object? result = cmd.ExecuteScalar();
            return result != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static object SerializeAttributes(Dictionary<string, string> attributes)
    {
        return attributes.Count > 0 ? JsonSerializer.Serialize(attributes) : DBNull.Value;
    }

    private static string SerializeErrorCorrection<T>(T enumValue) where T : struct, Enum
    {
        long value = Convert.ToInt64(enumValue);
        return value != 0 ? enumValue.ToString() : "";
    }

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

            for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
            {
                if(SurfaceErrors[surfaceIndex] != SurfaceError.None)
                {
                    continue;
                }


                if (!SurfaceCheck.GetTriangles(SurfaceGmlIds[surfaceIndex], Precision, SurfacePlanes[surfaceIndex],
                 SurfaceContours[surfaceIndex], points3d, out int[] triangles))
                {
                    return false;
                }
                SurfaceTriangleIndices[surfaceIndex] = triangles; 
                if (!TryCreateHealedSurface(surfaceIndex, out var surface, ref min, ref max))
                {
                    return false;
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

            return true;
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

    private static bool WriteSurfaceToSqlite(Surface surface, int buildingPartSqlId, SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO Surfaces (SurfaceIdGml, BuildingPartId, SurfaceTypeId, Attributes, IsValid, Log) VALUES (@gml, @pid, @tid, @attr, @v, @log); SELECT last_insert_rowid()";
            var pGml = cmd.Parameters.Add("@gml", SqliteType.Text);
            var pBuildingPartId = cmd.Parameters.Add("@pid", SqliteType.Integer);
            var pSurfaceTypeId = cmd.Parameters.Add("@tid", SqliteType.Integer);
            var pAttr = cmd.Parameters.Add("@attr", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pGml.Value = surface.GmlId;
            pBuildingPartId.Value = buildingPartSqlId;
            pSurfaceTypeId.Value = (int)surface.SurfaceType;
            pAttr.Value = SerializeAttributes(surface.Attributes);
            pV.Value = surface.SurfaceErrors == SurfaceError.None ? 1 : 0;
            pLog.Value = SerializeErrorCorrection(surface.SurfaceErrors);

            object? result = cmd.ExecuteScalar();
            if (result == null)
                return false;

            int surfaceSqlId = (int)(long)result;

            // Write all polygons
            for (int polygonIndex = 0; polygonIndex < surface.Polygons.Length; polygonIndex++)
            {
                if (!WritePolygonToSqlite(surface.Polygons[polygonIndex], surfaceSqlId, connection))
                    return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool WritePolygonToSqlite(Polygon polygon, int surfaceSqlId, SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO Polygons (SurfaceId, PolygonIdGml, IsValid, Log) VALUES (@sid, @gml, @v, @log); SELECT last_insert_rowid()";
            var pSurfaceId = cmd.Parameters.Add("@sid", SqliteType.Integer);
            var pGml = cmd.Parameters.Add("@gml", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pSurfaceId.Value = surfaceSqlId;
            pGml.Value = polygon.GmlId;
            pV.Value = polygon.PolygonErrors == PolygonError.None ? 1 : 0;
            pLog.Value = SerializeErrorCorrection(polygon.PolygonErrors);

            object? result = cmd.ExecuteScalar();
            if (result == null)
                return false;

            int polygonSqlId = (int)(long)result;

            // Write all linear rings
            for (int ringIndex = 0; ringIndex < polygon.LinearRings.Length; ringIndex++)
            {
                if (!WriteLinearRingToSqlite(polygon.LinearRings[ringIndex], polygonSqlId, ringIndex, connection))
                    return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool WriteLinearRingToSqlite(LinearRing linearRing, int polygonSqlId, int ringIndex, SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO LinearRings (PolygonId, RingIndex, PosList, IsValid, Log) VALUES (@pid, @ri, @pos, @v, @log)";
            var pPolygonId = cmd.Parameters.Add("@pid", SqliteType.Integer);
            var pRingIndex = cmd.Parameters.Add("@ri", SqliteType.Integer);
            var pPosList = cmd.Parameters.Add("@pos", SqliteType.Text);
            var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
            var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

            pPolygonId.Value = polygonSqlId;
            pRingIndex.Value = ringIndex;
            pPosList.Value = linearRing.PosList ?? "";
            pV.Value = linearRing.LinearRingErrors == LinearRingError.None ? 1 : 0;
            pLog.Value = SerializeErrorCorrection(linearRing.LinearRingErrors);

            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

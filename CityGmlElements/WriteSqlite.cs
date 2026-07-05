using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;

using Microsoft.Data.Sqlite;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;

using static System.Net.WebRequestMethods;

namespace CityGmlElements;

public static class WriteSqlite
{
    static WriteSqlite()
    {
        // Teilt der SQLite-Bridge mit, die Windows-eigene DLL zu verwenden
        SQLitePCL.Batteries_V2.Init();
    }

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
    private static bool InitializeSurfaceTypes(SqliteConnection connection, SqliteTransaction transaction)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT INTO SurfaceTypes (Id, Name) VALUES (@id, @name)";
            var pId = cmd.Parameters.Add("@id", SqliteType.Integer);
            var pName = cmd.Parameters.Add("@name", SqliteType.Text);

            foreach (var surfaceType in Enum.GetValues<SurfaceType>())
            {
                pId.Value = (int)surfaceType;
                pName.Value = surfaceType.ToString();
                cmd.ExecuteNonQuery();
            }

            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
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

    private sealed class SqliteWriteContext : IDisposable
    {
        private readonly SqliteCommand _cityGmlFileCommand;
        private readonly SqliteParameter _cityGmlFileFilenameParameter;
        private readonly SqliteParameter _cityGmlFileIsValidParameter;
        private readonly SqliteParameter _cityGmlFileLogParameter;
        private readonly SqliteCommand _buildingCommand;
        private readonly SqliteParameter _buildingGmlIdParameter;
        private readonly SqliteParameter _buildingFileIdParameter;
        private readonly SqliteParameter _buildingAttributesParameter;
        private readonly SqliteParameter _buildingIsValidParameter;
        private readonly SqliteParameter _buildingLogParameter;
        private readonly SqliteCommand _buildingPartCommand;
        private readonly SqliteParameter _buildingPartGmlIdParameter;
        private readonly SqliteParameter _buildingPartBuildingIdParameter;
        private readonly SqliteParameter _buildingPartAttributesParameter;
        private readonly SqliteParameter _buildingPartIsValidParameter;
        private readonly SqliteParameter _buildingPartLogParameter;
        private readonly SqliteCommand _surfaceCommand;
        private readonly SqliteParameter _surfaceGmlIdParameter;
        private readonly SqliteParameter _surfaceBuildingPartIdParameter;
        private readonly SqliteParameter _surfaceTypeIdParameter;
        private readonly SqliteParameter _surfaceAttributesParameter;
        private readonly SqliteParameter _surfaceIsValidParameter;
        private readonly SqliteParameter _surfaceLogParameter;
        private readonly SqliteCommand _polygonCommand;
        private readonly SqliteParameter _polygonSurfaceIdParameter;
        private readonly SqliteParameter _polygonGmlIdParameter;
        private readonly SqliteParameter _polygonIsValidParameter;
        private readonly SqliteParameter _polygonLogParameter;
        private readonly SqliteCommand _linearRingCommand;
        private readonly SqliteParameter _linearRingPolygonIdParameter;
        private readonly SqliteParameter _linearRingIndexParameter;
        private readonly SqliteParameter _linearRingPosListParameter;
        private readonly SqliteParameter _linearRingIsValidParameter;
        private readonly SqliteParameter _linearRingLogParameter;

        public SqliteWriteContext(SqliteConnection connection, SqliteTransaction transaction)
        {
            _cityGmlFileCommand = connection.CreateCommand();
            _cityGmlFileCommand.Transaction = transaction;
            _cityGmlFileCommand.CommandText = "INSERT INTO CityGmlFiles (Filename, IsValid, Log) VALUES (@fn, @v, @log) RETURNING Id";
            _cityGmlFileFilenameParameter = _cityGmlFileCommand.Parameters.Add("@fn", SqliteType.Text);
            _cityGmlFileIsValidParameter = _cityGmlFileCommand.Parameters.Add("@v", SqliteType.Integer);
            _cityGmlFileLogParameter = _cityGmlFileCommand.Parameters.Add("@log", SqliteType.Text);
            _cityGmlFileCommand.Prepare();

            _buildingCommand = connection.CreateCommand();
            _buildingCommand.Transaction = transaction;
            _buildingCommand.CommandText = "INSERT INTO Buildings (BuildingIdGml, FileId, Attributes, IsValid, Log) VALUES (@gml, @fid, @attr, @v, @log) RETURNING Id";
            _buildingGmlIdParameter = _buildingCommand.Parameters.Add("@gml", SqliteType.Text);
            _buildingFileIdParameter = _buildingCommand.Parameters.Add("@fid", SqliteType.Integer);
            _buildingAttributesParameter = _buildingCommand.Parameters.Add("@attr", SqliteType.Text);
            _buildingIsValidParameter = _buildingCommand.Parameters.Add("@v", SqliteType.Integer);
            _buildingLogParameter = _buildingCommand.Parameters.Add("@log", SqliteType.Text);
            _buildingCommand.Prepare();

            _buildingPartCommand = connection.CreateCommand();
            _buildingPartCommand.Transaction = transaction;
            _buildingPartCommand.CommandText = "INSERT INTO BuildingParts (PartIdGml, BuildingId, Attributes, IsValid, Log) VALUES (@pgml, @bid, @attr, @v, @log) RETURNING Id";
            _buildingPartGmlIdParameter = _buildingPartCommand.Parameters.Add("@pgml", SqliteType.Text);
            _buildingPartBuildingIdParameter = _buildingPartCommand.Parameters.Add("@bid", SqliteType.Integer);
            _buildingPartAttributesParameter = _buildingPartCommand.Parameters.Add("@attr", SqliteType.Text);
            _buildingPartIsValidParameter = _buildingPartCommand.Parameters.Add("@v", SqliteType.Integer);
            _buildingPartLogParameter = _buildingPartCommand.Parameters.Add("@log", SqliteType.Text);
            _buildingPartCommand.Prepare();

            _surfaceCommand = connection.CreateCommand();
            _surfaceCommand.Transaction = transaction;
            _surfaceCommand.CommandText = "INSERT INTO Surfaces (SurfaceIdGml, BuildingPartId, SurfaceTypeId, Attributes, IsValid, Log) VALUES (@gml, @pid, @tid, @attr, @v, @log) RETURNING Id";
            _surfaceGmlIdParameter = _surfaceCommand.Parameters.Add("@gml", SqliteType.Text);
            _surfaceBuildingPartIdParameter = _surfaceCommand.Parameters.Add("@pid", SqliteType.Integer);
            _surfaceTypeIdParameter = _surfaceCommand.Parameters.Add("@tid", SqliteType.Integer);
            _surfaceAttributesParameter = _surfaceCommand.Parameters.Add("@attr", SqliteType.Text);
            _surfaceIsValidParameter = _surfaceCommand.Parameters.Add("@v", SqliteType.Integer);
            _surfaceLogParameter = _surfaceCommand.Parameters.Add("@log", SqliteType.Text);
            _surfaceCommand.Prepare();

            _polygonCommand = connection.CreateCommand();
            _polygonCommand.Transaction = transaction;
            _polygonCommand.CommandText = "INSERT INTO Polygons (SurfaceId, PolygonIdGml, IsValid, Log) VALUES (@sid, @gml, @v, @log) RETURNING Id";
            _polygonSurfaceIdParameter = _polygonCommand.Parameters.Add("@sid", SqliteType.Integer);
            _polygonGmlIdParameter = _polygonCommand.Parameters.Add("@gml", SqliteType.Text);
            _polygonIsValidParameter = _polygonCommand.Parameters.Add("@v", SqliteType.Integer);
            _polygonLogParameter = _polygonCommand.Parameters.Add("@log", SqliteType.Text);
            _polygonCommand.Prepare();

            _linearRingCommand = connection.CreateCommand();
            _linearRingCommand.Transaction = transaction;
            _linearRingCommand.CommandText = "INSERT INTO LinearRings (PolygonId, RingIndex, PosList, IsValid, Log) VALUES (@pid, @ri, @pos, @v, @log)";
            _linearRingPolygonIdParameter = _linearRingCommand.Parameters.Add("@pid", SqliteType.Integer);
            _linearRingIndexParameter = _linearRingCommand.Parameters.Add("@ri", SqliteType.Integer);
            _linearRingPosListParameter = _linearRingCommand.Parameters.Add("@pos", SqliteType.Text);
            _linearRingIsValidParameter = _linearRingCommand.Parameters.Add("@v", SqliteType.Integer);
            _linearRingLogParameter = _linearRingCommand.Parameters.Add("@log", SqliteType.Text);
            _linearRingCommand.Prepare();
        }

        public int InsertCityGmlFile(CityGmlFile cityGmlFile)
        {
            _cityGmlFileFilenameParameter.Value = cityGmlFile.Filename;
            _cityGmlFileIsValidParameter.Value = cityGmlFile.IsValid ? 1 : 0;
            _cityGmlFileLogParameter.Value = cityGmlFile.Log;
            return checked((int)(long)_cityGmlFileCommand.ExecuteScalar()!);
        }

        public int InsertBuilding(int cityGmlFileSqlId, Building building)
        {
            _buildingGmlIdParameter.Value = building.GmlId;
            _buildingFileIdParameter.Value = cityGmlFileSqlId;
            _buildingAttributesParameter.Value = SerializeAttributes(building.Attributes);
            _buildingIsValidParameter.Value = building.IsValid ? 1 : 0;
            _buildingLogParameter.Value = building.Log;
            return checked((int)(long)_buildingCommand.ExecuteScalar()!);
        }

        public int InsertBuildingPart(int buildingSqlId, BuildingPart buildingPart)
        {
            _buildingPartGmlIdParameter.Value = (object?)buildingPart.PartGmlId ?? DBNull.Value;
            _buildingPartBuildingIdParameter.Value = buildingSqlId;
            _buildingPartAttributesParameter.Value = SerializeAttributes(buildingPart.Attributes);
            _buildingPartIsValidParameter.Value = buildingPart.BuildingPartErrors == BuildingPartError.None ? 1 : 0;
            _buildingPartLogParameter.Value = SerializeErrorCorrection(buildingPart.BuildingPartErrors);
            return checked((int)(long)_buildingPartCommand.ExecuteScalar()!);
        }

        public int InsertSurface(int buildingPartSqlId, Surface surface)
        {
            _surfaceGmlIdParameter.Value = surface.GmlId;
            _surfaceBuildingPartIdParameter.Value = buildingPartSqlId;
            _surfaceTypeIdParameter.Value = (int)surface.SurfaceType;
            _surfaceAttributesParameter.Value = SerializeAttributes(surface.Attributes);
            _surfaceIsValidParameter.Value = surface.SurfaceErrors == SurfaceError.None ? 1 : 0;
            _surfaceLogParameter.Value = SerializeErrorCorrection(surface.SurfaceErrors);
            return checked((int)(long)_surfaceCommand.ExecuteScalar()!);
        }

        public int InsertPolygon(int surfaceSqlId, Polygon polygon)
        {
            _polygonSurfaceIdParameter.Value = surfaceSqlId;
            _polygonGmlIdParameter.Value = polygon.GmlId;
            _polygonIsValidParameter.Value = polygon.PolygonErrors == PolygonError.None ? 1 : 0;
            _polygonLogParameter.Value = SerializeErrorCorrection(polygon.PolygonErrors);
            return checked((int)(long)_polygonCommand.ExecuteScalar()!);
        }

        public void InsertLinearRing(int polygonSqlId, int ringIndex, LinearRing linearRing)
        {
            _linearRingPolygonIdParameter.Value = polygonSqlId;
            _linearRingIndexParameter.Value = ringIndex;
            _linearRingPosListParameter.Value = linearRing.PosList ?? string.Empty;
            _linearRingIsValidParameter.Value = linearRing.LinearRingErrors == LinearRingError.None ? 1 : 0;
            _linearRingLogParameter.Value = SerializeErrorCorrection(linearRing.LinearRingErrors);
            _linearRingCommand.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _linearRingCommand.Dispose();
            _polygonCommand.Dispose();
            _surfaceCommand.Dispose();
            _buildingPartCommand.Dispose();
            _buildingCommand.Dispose();
            _cityGmlFileCommand.Dispose();
        }
    }

    public static bool WriteToSqlite(string sqliteFilePath, ReadOnlySpan<CityGmlFile> cityGmlFiles)
    {
        if (!WriteToSqlite(sqliteFilePath, out var connection))
        {
            Console.WriteLine("Error: Failed to create SQLite database.");
            return false;
        }

        using var sqliteConnection = connection;
        using var transaction = sqliteConnection.BeginTransaction();
        using var writeContext = new SqliteWriteContext(sqliteConnection, transaction);

        try
        {
            foreach (var cityGmlFile in cityGmlFiles)
            {
                if (!WriteToSqlite(writeContext, cityGmlFile, out var cityGmlFileSqlId))
                {
                    Console.WriteLine("  Warning: Failed to write CityGmlFile to database.");
                    continue;
                }

                Console.WriteLine($"  CityGmlFile ID: {cityGmlFileSqlId}");

                foreach (var building in cityGmlFile.Buildings)
                {
                    Console.WriteLine($"  Building: {building.GmlId}");

                    if (!WriteToSqlite(writeContext, cityGmlFileSqlId, building, out var buildingSqlId))
                    {
                        Console.WriteLine("    Warning: Failed to write Building to database.");
                        continue;
                    }

                    foreach (var buildingPart in building.BuildingParts)
                    {
                        if (!WriteToSqlite(writeContext, buildingSqlId, buildingPart))
                        {
                            Console.WriteLine("      Error: Failed to write invalid BuildingPart to database.");
                        }
                    }
                }
            }

            transaction.Commit();
            return true;
        }
        catch (SqliteException)
        {
            transaction.Rollback();
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool WriteToSqlite(string sqliteFilePath, out SqliteConnection connection)
    {
        connection = null!;

        try
        {
            if (System.IO.File.Exists(sqliteFilePath))
                System.IO.File.Delete(sqliteFilePath);

            connection = new SqliteConnection($"Data Source={sqliteFilePath}");
            connection.Open();

            using var transaction = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = Schema;
                cmd.ExecuteNonQuery();
            }

            if (!InitializeSurfaceTypes(connection, transaction))
            {
                connection.Dispose();
                connection = null!;
                return false;
            }

            transaction.Commit();
            return true;
        }
        catch (SqliteException)
        {
            connection?.Dispose();
            connection = null!;
            return false;
        }
        catch (InvalidOperationException)
        {
            connection?.Dispose();
            connection = null!;
            return false;
        }
    }

    //private static bool WriteHealedBuildingPartToSqlite(BuildingPart buildingPart, SqliteConnection connection)
    //{
    //    try
    //    {
    //        // Construct the healed BuildingPart from current solid state
    //        var surfaces = new List<Surface>(SurfaceAttributes.Count + InvalidSurfaces.Count);
    //        var points3d = CollectionsMarshal.AsSpan(Points);
    //        surfaces.AddRange(InvalidSurfaces);
    //        var min = Vector256.Create(double.MaxValue);
    //        var max = Vector256.Create(double.MaxValue);
    //        bool failed = false;

    //        for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
    //        {
    //            if (SurfaceErrors[surfaceIndex] != SurfaceError.None)
    //            {
    //                var s = new Surface(
    //                  SurfaceTypes[surfaceIndex],
    //                  SurfaceGmlIds[surfaceIndex],
    //                  SurfaceAttributes[surfaceIndex],
    //                  SurfaceErrors[surfaceIndex],
    //                  SurfaceCorrections[surfaceIndex],
    //                  [],
    //                  -1,
    //                  -1);
    //                surfaces.Add(s);
    //                continue;
    //            }


    //            if (!SurfaceCheck.GetTriangles(SurfaceGmlIds[surfaceIndex], Precision, SurfacePlanes[surfaceIndex],
    //             SurfaceContours[surfaceIndex], points3d, out int[] triangles))
    //            {
    //                failed = true;
    //                Errors |= BuildingPartError.HealingFailed;
    //                surfaces.Clear();
    //                break;
    //            }
    //            SurfaceTriangleIndices[surfaceIndex] = triangles;
    //            if (!TryCreateHealedSurface(surfaceIndex, out var surface, ref min, ref max))
    //            {
    //                failed = true;
    //                Errors |= BuildingPartError.HealingFailed;
    //                surfaces.Clear();
    //                break;
    //            }
    //            surfaces.Add(surface);
    //        }

    //        var healedBuildingPart = new BuildingPart(
    //            BuildingGmlId,
    //            GmlId,
    //            buildingPart.Attributes,
    //            Errors,
    //            buildingPart.BuildingPartCorrections | BuildingPartCorrection.SurfacesChanged,
    //            -1,
    //            -1,
    //            -1,
    //            min + Anchor,
    //            max + Anchor,
    //            [.. surfaces]);

    //        // Write the healed BuildingPart to database
    //        using var cmd = connection.CreateCommand();
    //        cmd.CommandText = "INSERT INTO BuildingParts (PartIdGml, BuildingId, Attributes, IsValid, Log) VALUES (@pgml, @bid, @attr, @v, @log); SELECT last_insert_rowid()";
    //        var pPartGml = cmd.Parameters.Add("@pgml", SqliteType.Text);
    //        var pBuildingId = cmd.Parameters.Add("@bid", SqliteType.Integer);
    //        var pAttr = cmd.Parameters.Add("@attr", SqliteType.Text);
    //        var pV = cmd.Parameters.Add("@v", SqliteType.Integer);
    //        var pLog = cmd.Parameters.Add("@log", SqliteType.Text);

    //        pPartGml.Value = (object?)healedBuildingPart.PartGmlId ?? DBNull.Value;
    //        pBuildingId.Value = BuildingSqlId;
    //        pAttr.Value = SerializeAttributes(healedBuildingPart.Attributes);
    //        pV.Value = healedBuildingPart.BuildingPartErrors == BuildingPartError.None ? 1 : 0;
    //        pLog.Value = SerializeErrorCorrection(healedBuildingPart.BuildingPartErrors);

    //        object? result = cmd.ExecuteScalar();
    //        if (result == null)
    //            return false;

    //        int buildingPartSqlId = (int)(long)result;

    //        // Write all surfaces
    //        for (int surfaceIndex = 0; surfaceIndex < healedBuildingPart.Surfaces.Length; surfaceIndex++)
    //        {
    //            if (!WriteSurfaceToSqlite(healedBuildingPart.Surfaces[surfaceIndex], buildingPartSqlId, connection))
    //                return false;
    //        }

    //        return failed;
    //    }
    //    catch (Exception)
    //    {
    //        return false;
    //    }
    //}

    private static bool WriteToSqlite(SqliteWriteContext writeContext, CityGmlFile cityGmlFile, out int cityGmlFileSqlId)
    {
        cityGmlFileSqlId = -1;

        try
        {
            cityGmlFileSqlId = writeContext.InsertCityGmlFile(cityGmlFile);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool WriteToSqlite(SqliteWriteContext writeContext, int cityGmlFileSqlId, Building building, out int buildingSqlId)
    {
        buildingSqlId = -1;

        try
        {
            buildingSqlId = writeContext.InsertBuilding(cityGmlFileSqlId, building);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool WriteToSqlite(SqliteWriteContext writeContext, int buildingSqlId, BuildingPart buildingPart)
    {
        try
        {
            var buildingPartSqlId = writeContext.InsertBuildingPart(buildingSqlId, buildingPart);
            foreach (var surface in buildingPart.Surfaces)
            {
                if (!WriteSurfaceToSqlite(surface, buildingPartSqlId, writeContext))
                    return false;
            }

            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool WriteSurfaceToSqlite(Surface surface, int buildingPartSqlId, SqliteWriteContext writeContext)
    {
        try
        {
            var surfaceSqlId = writeContext.InsertSurface(buildingPartSqlId, surface);
            foreach (var polygon in surface.Polygons)
            {
                if (!WritePolygonToSqlite(polygon, surfaceSqlId, writeContext))
                    return false;
            }

            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool WritePolygonToSqlite(Polygon polygon, int surfaceSqlId, SqliteWriteContext writeContext)
    {
        try
        {
            var polygonSqlId = writeContext.InsertPolygon(surfaceSqlId, polygon);
            for (int ringIndex = 0; ringIndex < polygon.LinearRings.Length; ringIndex++)
            {
                if (!WriteLinearRingToSqlite(polygon.LinearRings[ringIndex], polygonSqlId, ringIndex, writeContext))
                    return false;
            }

            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool WriteLinearRingToSqlite(LinearRing linearRing, int polygonSqlId, int ringIndex, SqliteWriteContext writeContext)
    {
        try
        {
            writeContext.InsertLinearRing(polygonSqlId, ringIndex, linearRing);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

}

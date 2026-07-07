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
using System.Text.Json.Serialization;

namespace CityGmlElements;

/// <summary>
/// Source-generierter JSON-Kontext für die Attribut-Serialisierung. Notwendig, damit
/// <see cref="WriteSqlite.SerializeAttributes"/> unter <c>PublishTrimmed</c> zuverlässig
/// funktioniert – die reflexionsbasierte <see cref="JsonSerializer.Serialize{TValue}(TValue, JsonSerializerOptions?)"/>-
/// Überladung kann vom Trimmer entfernte Metadaten benötigen und im getrimmten Release-Build
/// stillschweigend fehlschlagen.
/// </summary>
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class AttributesJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Persistiert das eingelesene/geheilte CityGML-Domänenmodell in eine SQLite-Datenbank
/// (<c>Microsoft.Data.Sqlite</c> mit der Windows-eigenen <c>winsqlite3</c>-Bridge). Jede Ebene
/// (CityGmlFile → Building → BuildingPart → Surface → Polygon → LinearRing) landet in einer
/// eigenen Tabelle mit <c>IsValid</c>/<c>Log</c>-Spalten; alle <c>WriteToSqlite</c>-Overloads
/// werfen bewusst keine Exceptions nach außen, sondern fangen SQLite-/Operations-Fehler ab und
/// melden sie über den Rückgabewert.
/// </summary>
public static class WriteSqlite
{
    static WriteSqlite()
    {
        // Teilt der SQLite-Bridge mit, die Windows-eigene DLL (winsqlite3) statt einer
        // gebündelten nativen SQLite-DLL zu verwenden.
        SQLitePCL.Batteries_V2.Init();
    }

    /// <summary>DDL für eine frisch angelegte Datenbank; wird von <see cref="WriteToSqlite(string, out SqliteConnection)"/> einmalig ausgeführt.</summary>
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
    /// <summary>Befüllt die Lookup-Tabelle <c>SurfaceTypes</c> einmalig mit allen Werten des <see cref="SurfaceType"/>-Enums.</summary>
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

    /// <summary>Serialisiert generische Attribute als JSON-Text für die <c>Attributes</c>-Spalte, oder <see cref="DBNull.Value"/> wenn keine vorhanden sind.</summary>
    private static object SerializeAttributes(Dictionary<string, string> attributes)
    {
        return attributes.Count > 0
            ? JsonSerializer.Serialize(attributes, AttributesJsonContext.Default.DictionaryStringString)
            : DBNull.Value;
    }

    /// <summary>Formatiert ein Fehler-/Korrektur-Flag-Enum für die <c>Log</c>-Spalte: leerer String bei <c>None</c> (Wert 0), sonst die gesetzten Flag-Namen.</summary>
    private static string SerializeErrorCorrection<T>(T enumValue) where T : struct, Enum
    {
        long value = Convert.ToInt64(enumValue);
        return value != 0 ? enumValue.ToString() : "";
    }

    /// <summary>
    /// Hält für die Dauer einer Transaktion vorbereitete (<c>Prepare()</c>) Insert-Commands für
    /// jede Tabellenebene bereit, um wiederholte Command-Neuanlage/-Parsing pro Zeile zu vermeiden.
    /// Eine Instanz gehört zu genau einer <see cref="SqliteTransaction"/> und wird pro verarbeiteter
    /// GML-Datei neu erzeugt (siehe <c>Program.cs</c>).
    /// </summary>
    public sealed class SqliteWriteContext : IDisposable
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
        private readonly SqliteCommand _buildingUpdateValidityCommand;
        private readonly SqliteParameter _buildingUpdateIdParameter;
        private readonly SqliteParameter _buildingUpdateIsValidParameter;
        private readonly SqliteParameter _buildingUpdateLogParameter;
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

            // Ermöglicht es, den bereits geschriebenen Building-Datensatz nachträglich als
            // ungültig zu markieren, sobald das Heilungsergebnis seiner BuildingParts bekannt ist
            // (die Building-Zeile muss vor ihren BuildingParts existieren, das Ergebnis der
            // Heilung aber erst danach).
            _buildingUpdateValidityCommand = connection.CreateCommand();
            _buildingUpdateValidityCommand.Transaction = transaction;
            _buildingUpdateValidityCommand.CommandText = "UPDATE Buildings SET IsValid = @v, Log = @log WHERE Id = @id";
            _buildingUpdateIsValidParameter = _buildingUpdateValidityCommand.Parameters.Add("@v", SqliteType.Integer);
            _buildingUpdateLogParameter = _buildingUpdateValidityCommand.Parameters.Add("@log", SqliteType.Text);
            _buildingUpdateIdParameter = _buildingUpdateValidityCommand.Parameters.Add("@id", SqliteType.Integer);
            _buildingUpdateValidityCommand.Prepare();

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

        /// <summary>Fügt einen <c>CityGmlFiles</c>-Datensatz ein und liefert dessen generierte Id.</summary>
        public int InsertCityGmlFile(CityGmlFile cityGmlFile)
        {
            _cityGmlFileFilenameParameter.Value = cityGmlFile.Filename;
            _cityGmlFileIsValidParameter.Value = cityGmlFile.IsValid ? 1 : 0;
            _cityGmlFileLogParameter.Value = cityGmlFile.Log;
            return checked((int)(long)_cityGmlFileCommand.ExecuteScalar()!);
        }

        /// <summary>Fügt einen <c>Buildings</c>-Datensatz ein und liefert dessen generierte Id.</summary>
        public int InsertBuilding(int cityGmlFileSqlId, Building building)
        {
            _buildingGmlIdParameter.Value = building.GmlId;
            _buildingFileIdParameter.Value = cityGmlFileSqlId;
            _buildingAttributesParameter.Value = SerializeAttributes(building.Attributes);
            _buildingIsValidParameter.Value = building.IsValid ? 1 : 0;
            _buildingLogParameter.Value = building.Log;
            return checked((int)(long)_buildingCommand.ExecuteScalar()!);
        }

        /// <summary>
        /// Markiert einen bereits geschriebenen Building-Datensatz nachträglich als ungültig,
        /// z. B. wenn eine oder mehrere seiner BuildingParts nicht geheilt werden konnten.
        /// </summary>
        public void UpdateBuildingValidity(int buildingSqlId, bool isValid, string log)
        {
            _buildingUpdateIsValidParameter.Value = isValid ? 1 : 0;
            _buildingUpdateLogParameter.Value = log;
            _buildingUpdateIdParameter.Value = buildingSqlId;
            _buildingUpdateValidityCommand.ExecuteNonQuery();
        }

        /// <summary>
        /// Fügt einen <c>BuildingParts</c>-Datensatz ein. <c>IsValid</c>/<c>Log</c> werden dabei
        /// automatisch aus <see cref="BuildingPart.BuildingPartErrors"/> abgeleitet — anders als bei
        /// <see cref="Building"/> gibt es hier kein separates <c>IsValid</c>-Feld auf dem Domänenobjekt.
        /// </summary>
        public int InsertBuildingPart(int buildingSqlId, BuildingPart buildingPart)
        {
            _buildingPartGmlIdParameter.Value = (object?)buildingPart.PartGmlId ?? DBNull.Value;
            _buildingPartBuildingIdParameter.Value = buildingSqlId;
            _buildingPartAttributesParameter.Value = SerializeAttributes(buildingPart.Attributes);
            _buildingPartIsValidParameter.Value = buildingPart.BuildingPartErrors == BuildingPartError.None ? 1 : 0;
            _buildingPartLogParameter.Value = SerializeErrorCorrection(buildingPart.BuildingPartErrors);
            return checked((int)(long)_buildingPartCommand.ExecuteScalar()!);
        }

        /// <summary>Fügt einen <c>Surfaces</c>-Datensatz ein und liefert dessen generierte Id.</summary>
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

        /// <summary>Fügt einen <c>Polygons</c>-Datensatz ein und liefert dessen generierte Id.</summary>
        public int InsertPolygon(int surfaceSqlId, Polygon polygon)
        {
            _polygonSurfaceIdParameter.Value = surfaceSqlId;
            _polygonGmlIdParameter.Value = polygon.GmlId;
            _polygonIsValidParameter.Value = polygon.PolygonErrors == PolygonError.None ? 1 : 0;
            _polygonLogParameter.Value = SerializeErrorCorrection(polygon.PolygonErrors);
            return checked((int)(long)_polygonCommand.ExecuteScalar()!);
        }

        /// <summary>Fügt einen <c>LinearRings</c>-Datensatz ein (zusammengesetzter Primärschlüssel Polygon+RingIndex, daher kein Rückgabewert).</summary>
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
            _buildingUpdateValidityCommand.Dispose();
            _buildingCommand.Dispose();
            _cityGmlFileCommand.Dispose();
        }
    }

    /// <summary>
    /// Komfort-Overload: legt die Datenbank neu an und schreibt mehrere <see cref="CityGmlFile"/>s
    /// in einer einzigen Transaktion. Wird von der aktuellen Pipeline nicht genutzt (dort läuft je
    /// Datei eine eigene Transaktion, siehe <c>Program.cs</c>) — vorhanden für Aufrufer, die den
    /// gesamten Batch atomar committen/rollbacken wollen.
    /// </summary>
    /// <param name="messages">Warn-/Fehlermeldungen zu übersprungenen Einträgen, auch bei Rückgabe <c>true</c>.</param>
    public static bool WriteToSqlite(string sqliteFilePath, ReadOnlySpan<CityGmlFile> cityGmlFiles, out string[] messages)
    {
        var messageList = new List<string>();
        if (!WriteToSqlite(sqliteFilePath, out var connection))
        {
            messageList.Add("Error: Failed to create SQLite database.");
            messages = messageList.ToArray();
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
                    messageList.Add($"Warning: Failed to write CityGmlFile '{cityGmlFile.Filename}' to database.");
                    continue;
                }

                Console.WriteLine($"  CityGmlFile ID: {cityGmlFileSqlId}");

                foreach (var building in cityGmlFile.Buildings)
                {
                    if (!WriteToSqlite(writeContext, cityGmlFileSqlId, building, out var buildingSqlId))
                    {
                        messageList.Add($"Warning: Failed to write Building '{building.GmlId}' to database.");
                        continue;
                    }

                    foreach (var buildingPart in building.BuildingParts)
                    {
                        if (!WriteToSqlite(writeContext, buildingSqlId, buildingPart))
                        {
                            messageList.Add($"Error: Failed to write invalid BuildingPart '{(buildingPart.BuildingGmlId is null ? building.GmlId : buildingPart.BuildingGmlId)}' to database.");
                        }
                    }
                }
            }

            transaction.Commit();
            messages = messageList.ToArray();
            return true;
        }
        catch (SqliteException)
        {
            transaction.Rollback();
            messageList.Add("Error: SQLite exception occurred during writing to database.");
            messages = messageList.ToArray();
            return false;
        }
        catch (InvalidOperationException)
        {
            messageList.Add("Error: Invalid operation occurred during writing to database.");
            messages = messageList.ToArray();
            return false;
        }
    }

    /// <summary>
    /// Legt eine neue SQLite-Datenbank unter <paramref name="sqliteFilePath"/> an (eine evtl.
    /// vorhandene Datei wird vorher gelöscht — jeder Lauf erzeugt also eine frische Datenbank),
    /// führt das Schema aus und befüllt die <c>SurfaceTypes</c>-Lookup-Tabelle.
    /// </summary>
    public static bool WriteToSqlite(string sqliteFilePath, out SqliteConnection connection)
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

    /// <summary>Schreibt einen <see cref="CityGmlFile"/>-Datensatz über einen bestehenden <see cref="SqliteWriteContext"/>.</summary>
    public static bool WriteToSqlite(SqliteWriteContext writeContext, CityGmlFile cityGmlFile, out int cityGmlFileSqlId)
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

    /// <summary>Schreibt einen <see cref="Building"/>-Datensatz. Dessen <c>BuildingParts</c> werden separat über die entsprechende Overload geschrieben.</summary>
    public static bool WriteToSqlite(SqliteWriteContext writeContext, int cityGmlFileSqlId, Building building, out int buildingSqlId)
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

    /// <summary>
    /// Markiert einen bereits geschriebenen Building-Datensatz nachträglich als ungültig
    /// (z. B. weil das Heilen einer oder mehrerer seiner BuildingParts fehlgeschlagen ist).
    /// </summary>
    public static bool TryUpdateBuildingValidity(SqliteWriteContext writeContext, int buildingSqlId, bool isValid, string log)
    {
        try
        {
            writeContext.UpdateBuildingValidity(buildingSqlId, isValid, log);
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

    /// <summary>
    /// Schreibt einen <see cref="BuildingPart"/> samt seiner kompletten Surface/Polygon/LinearRing-
    /// Hierarchie. Bricht beim ersten Fehler auf einer tieferen Ebene ab (<c>return false</c>) —
    /// der Aufrufer (siehe <c>Program.cs</c>) schreibt hier ausschließlich bereits erfolgreich
    /// geheilte BuildingParts, sodass ein Fehlschlag an dieser Stelle einen reinen DB-/IO-Fehler
    /// bedeutet, keinen inhaltlichen Heilungsfehler.
    /// </summary>
    public static bool WriteToSqlite(SqliteWriteContext writeContext, int buildingSqlId, BuildingPart buildingPart)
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

    /// <summary>Schreibt eine <see cref="Surface"/> samt ihrer Polygone.</summary>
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

    /// <summary>Schreibt ein <see cref="Polygon"/> samt seiner Ringe (Index 0 = Außenring, weitere Indizes = Löcher).</summary>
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

    /// <summary>Schreibt einen einzelnen <see cref="LinearRing"/> eines Polygons.</summary>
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

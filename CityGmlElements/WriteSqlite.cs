using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.Data.Sqlite;

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CityGmlElements;

/// <summary>Transaktionaler SQLite-Writer für DTO-Geometrie, Quality-Issues und Reparaturaktionen.</summary>
public static class WriteSqlite
{
    static WriteSqlite() => SQLitePCL.Batteries_V2.Init();

    private const string Schema = """
        create table CityGmlFiles(Id integer primary key, Filename text not null, IsValid integer not null, Log text not null);
        create table Buildings(Id integer primary key, BuildingIdGml text not null, FileId integer not null references CityGmlFiles,
            Attributes text, IsValid integer not null, Log text not null);
        create table BuildingParts(Id integer primary key, PartIdGml text, BuildingId integer not null references Buildings,
            Attributes text, IsValid integer not null, Log text not null);
        create table SurfaceTypes(Id integer primary key, Name text not null unique);
        create table GeometryTypes(Id integer primary key, Name text not null unique);
        create table Surfaces(Id integer primary key, SurfaceIdGml text not null,
            BuildingPartId integer not null references BuildingParts, SurfaceTypeId integer not null references SurfaceTypes,
            Attributes text, IsValid integer not null, Log text not null);
        create table SurfaceGeometries(Id integer primary key, SurfaceId integer not null references Surfaces,
            GeometryIdGml text not null, GeometryTypeId integer not null references GeometryTypes,
            IsValid integer not null, Log text not null);
        create table PosLists(SurfaceGeometryId integer not null references SurfaceGeometries, PosListIndex integer not null,
            PosList text not null, IsValid integer not null, Log text not null,
            primary key(SurfaceGeometryId, PosListIndex)) without rowid;
        create table QualityIssues(Id integer primary key, OwnerType text not null, OwnerId integer not null,
            OwnerSubIndex integer not null default -1, Code text not null, Severity text not null, Stage text not null,
            TargetKind text not null, TargetGmlId text, SurfaceIndex integer not null, GeometryIndex integer not null,
            PosListIndex integer not null, ElementIndex integer not null, Parameters text);
        create table RepairActions(Id integer primary key, OwnerType text not null, OwnerId integer not null,
            OwnerSubIndex integer not null default -1, Code text not null, Outcome text not null, Stage text not null,
            TargetKind text not null, TargetGmlId text, ResolvedIssueCodes text, Parameters text);
        create table Validations(Id integer primary key, ToolName text not null, ToolVersion text not null,
            Configuration text not null, CreatedAt text not null, Decimals integer not null,
            PointThreshold real not null, PlaneThreshold real not null, BuildingFunctions text,
            InputDirectory text not null);
        """;

    private const string IndexSchema = """
        create index Buildings_FileId_ix on Buildings(FileId);
        create index BuildingParts_BuildingId_ix on BuildingParts(BuildingId);
        create index Surfaces_BuildingPartId_ix on Surfaces(BuildingPartId);
        create index SurfaceGeometries_SurfaceId_ix on SurfaceGeometries(SurfaceId);
        create index QualityIssues_Owner_ix on QualityIssues(OwnerType, OwnerId, OwnerSubIndex);
        create index RepairActions_Owner_ix on RepairActions(OwnerType, OwnerId, OwnerSubIndex);
        """;

    public sealed class SqliteWriteContext : IDisposable
    {
        private static readonly string[] SeverityNames = Enum.GetNames<QualitySeverity>();
        private static readonly string[] StageNames = Enum.GetNames<QualityStage>();
        private static readonly string[] TargetKindNames = Enum.GetNames<GeometryTargetKind>();
        private static readonly string[] OutcomeNames = Enum.GetNames<RepairOutcome>();

        private readonly SqliteConnection _connection;
        private readonly ArrayBufferWriter<byte> _jsonBuffer = new(256);
        private readonly Utf8JsonWriter _jsonWriter;
        private readonly SqliteCommand _file;
        private readonly SqliteCommand _fileUpdate;
        private readonly SqliteCommand _building;
        private readonly SqliteCommand _buildingUpdate;
        private readonly SqliteCommand _part;
        private readonly SqliteCommand _surface;
        private readonly SqliteCommand _geometry;
        private readonly SqliteCommand _posList;
        private readonly SqliteCommand _issue;
        private readonly SqliteCommand _repair;

        public SqliteWriteContext(SqliteConnection connection, SqliteTransaction transaction)
        {
            _connection = connection;
            _jsonWriter = new Utf8JsonWriter(_jsonBuffer);
            _file = Prepare(connection, transaction,
                "insert into CityGmlFiles(Filename,IsValid,Log) values(@name,@valid,@log)",
                ("@name", SqliteType.Text), ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _fileUpdate = Prepare(connection, transaction,
                "update CityGmlFiles set IsValid=@valid,Log=@log where Id=@id",
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text), ("@id", SqliteType.Integer));
            _building = Prepare(connection, transaction,
                "insert into Buildings(BuildingIdGml,FileId,Attributes,IsValid,Log) values(@gml,@parent,@attributes,@valid,@log)",
                ("@gml", SqliteType.Text), ("@parent", SqliteType.Integer), ("@attributes", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _buildingUpdate = Prepare(connection, transaction,
                "update Buildings set IsValid=@valid,Log=@log where Id=@id",
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text), ("@id", SqliteType.Integer));
            _part = Prepare(connection, transaction,
                "insert into BuildingParts(PartIdGml,BuildingId,Attributes,IsValid,Log) values(@gml,@parent,@attributes,@valid,@log)",
                ("@gml", SqliteType.Text), ("@parent", SqliteType.Integer), ("@attributes", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _surface = Prepare(connection, transaction,
                "insert into Surfaces(SurfaceIdGml,BuildingPartId,SurfaceTypeId,Attributes,IsValid,Log) " +
                "values(@gml,@parent,@type,@attributes,@valid,@log)",
                ("@gml", SqliteType.Text), ("@parent", SqliteType.Integer), ("@type", SqliteType.Integer),
                ("@attributes", SqliteType.Text), ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _geometry = Prepare(connection, transaction,
                "insert into SurfaceGeometries(SurfaceId,GeometryIdGml,GeometryTypeId,IsValid,Log) " +
                "values(@parent,@gml,@type,@valid,@log)",
                ("@parent", SqliteType.Integer), ("@gml", SqliteType.Text), ("@type", SqliteType.Integer),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _posList = Prepare(connection, transaction,
                "insert into PosLists(SurfaceGeometryId,PosListIndex,PosList,IsValid,Log) values(@parent,@index,@pos,@valid,@log)",
                ("@parent", SqliteType.Integer), ("@index", SqliteType.Integer), ("@pos", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _issue = Prepare(connection, transaction,
                "insert into QualityIssues(OwnerType,OwnerId,OwnerSubIndex,Code,Severity,Stage,TargetKind,TargetGmlId," +
                "SurfaceIndex,GeometryIndex,PosListIndex,ElementIndex,Parameters) " +
                "values(@owner,@id,@sub,@code,@severity,@stage,@kind,@gml,@surface,@geometry,@posList,@element,@parameters)",
                ("@owner", SqliteType.Text), ("@id", SqliteType.Integer), ("@sub", SqliteType.Integer),
                ("@code", SqliteType.Text), ("@severity", SqliteType.Text), ("@stage", SqliteType.Text),
                ("@kind", SqliteType.Text), ("@gml", SqliteType.Text), ("@surface", SqliteType.Integer),
                ("@geometry", SqliteType.Integer), ("@posList", SqliteType.Integer), ("@element", SqliteType.Integer),
                ("@parameters", SqliteType.Text));
            _repair = Prepare(connection, transaction,
                "insert into RepairActions(OwnerType,OwnerId,OwnerSubIndex,Code,Outcome,Stage,TargetKind,TargetGmlId," +
                "ResolvedIssueCodes,Parameters) values(@owner,@id,@sub,@code,@outcome,@stage,@kind,@gml,@resolved,@parameters)",
                ("@owner", SqliteType.Text), ("@id", SqliteType.Integer), ("@sub", SqliteType.Integer),
                ("@code", SqliteType.Text), ("@outcome", SqliteType.Text), ("@stage", SqliteType.Text),
                ("@kind", SqliteType.Text), ("@gml", SqliteType.Text), ("@resolved", SqliteType.Text),
                ("@parameters", SqliteType.Text));
        }

        private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction transaction,
            string sql, params (string Name, SqliteType Type)[] parameters)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var parameter in parameters) command.Parameters.Add(parameter.Name, parameter.Type);
            command.Prepare();
            return command;
        }

        private int ExecuteId(SqliteCommand command)
        {
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("SQLite hierarchy insert did not affect exactly one row.");
            return checked((int)SQLitePCL.raw.sqlite3_last_insert_rowid(_connection.Handle));
        }

        private static void Set(SqliteCommand command, int index, object? value)
            => command.Parameters[index].Value = value ?? DBNull.Value;

        private object SerializeAttributes(Dictionary<string, string> attributes)
        {
            if (attributes.Count == 0) return DBNull.Value;
            BeginJsonObject();
            foreach (var (name, value) in attributes) _jsonWriter.WriteString(name, value);
            return CompleteJsonObject();
        }

        private string SerializeParameters(QualityParameter[] parameters)
        {
            if (parameters.Length == 0) return string.Empty;
            BeginJsonObject();
            for (int i = 0; i < parameters.Length; i++)
            {
                // Das bisherige Dictionary behielt bei doppeltem Namen nur den letzten Wert.
                bool superseded = false;
                for (int later = i + 1; later < parameters.Length; later++)
                {
                    if (!StringComparer.Ordinal.Equals(parameters[i].Name, parameters[later].Name)) continue;
                    superseded = true;
                    break;
                }
                if (!superseded) _jsonWriter.WriteString(parameters[i].Name, parameters[i].Value);
            }
            return CompleteJsonObject();
        }

        private void BeginJsonObject()
        {
            _jsonBuffer.Clear();
            _jsonWriter.Reset(_jsonBuffer);
            _jsonWriter.WriteStartObject();
        }

        private string CompleteJsonObject()
        {
            _jsonWriter.WriteEndObject();
            _jsonWriter.Flush();
            return Encoding.UTF8.GetString(_jsonBuffer.WrittenSpan);
        }

        public int InsertFile(CityGmlFile value)
        {
            Set(_file, 0, value.Filename); Set(_file, 1, value.IsValid ? 1 : 0); Set(_file, 2, value.Log);
            int id = ExecuteId(_file); InsertQuality("CityGmlFile", id, -1, value.Quality); return id;
        }

        public void CompleteFile(int id, CityGmlFile value)
        {
            Set(_fileUpdate, 0, value.IsValid ? 1 : 0);
            Set(_fileUpdate, 1, value.Log);
            Set(_fileUpdate, 2, id);
            if (_fileUpdate.ExecuteNonQuery() != 1)
                throw new InvalidOperationException($"CityGmlFile {id} not found.");
            InsertQuality("CityGmlFile", id, -1, value.Quality);
        }

        public int InsertBuilding(int parent, Building value)
        {
            Set(_building, 0, value.GmlId); Set(_building, 1, parent);
            Set(_building, 2, SerializeAttributes(value.Attributes)); Set(_building, 3, value.IsValid ? 1 : 0);
            Set(_building, 4, value.Log); int id = ExecuteId(_building); InsertQuality("Building", id, -1, value.Quality); return id;
        }

        public int InsertPart(int parent, BuildingPart value)
        {
            Set(_part, 0, value.PartGmlId); Set(_part, 1, parent);
            Set(_part, 2, SerializeAttributes(value.Attributes)); Set(_part, 3, value.IsValid ? 1 : 0);
            Set(_part, 4, value.Quality.ToShortLogString()); int id = ExecuteId(_part); InsertQuality("BuildingPart", id, -1, value.Quality); return id;
        }

        public int InsertSurface(int parent, Surface value)
        {
            Set(_surface, 0, value.GmlId); Set(_surface, 1, parent); Set(_surface, 2, (int)value.SurfaceType);
            Set(_surface, 3, SerializeAttributes(value.Attributes)); Set(_surface, 4, value.Quality.IsValid ? 1 : 0);
            Set(_surface, 5, value.Quality.ToShortLogString());
            int id = ExecuteId(_surface);
            InsertQuality("Surface", id, -1, value.Quality);
            return id;
        }

        public int InsertGeometry(int parent, SurfaceGeometry value)
        {
            Set(_geometry, 0, parent); Set(_geometry, 1, value.GmlId); Set(_geometry, 2, (int)value.GeometryType);
            Set(_geometry, 3, value.Quality.IsValid ? 1 : 0); Set(_geometry, 4, value.Quality.ToShortLogString());
            int id = ExecuteId(_geometry);
            InsertQuality("SurfaceGeometry", id, -1, value.Quality);
            return id;
        }

        public void InsertPosList(int parent, int index, PosList value, string posList)
        {
            Set(_posList, 0, parent); Set(_posList, 1, index); Set(_posList, 2, posList);
            Set(_posList, 3, value.Quality.IsValid ? 1 : 0); Set(_posList, 4, value.Quality.ToShortLogString());
            _posList.ExecuteNonQuery(); InsertQuality("PosList", parent, index, value.Quality);
        }

        public void UpdateBuildingValidity(int id, bool valid, string log)
        {
            Set(_buildingUpdate, 0, valid ? 1 : 0); Set(_buildingUpdate, 1, log); Set(_buildingUpdate, 2, id);
            if (_buildingUpdate.ExecuteNonQuery() != 1) throw new InvalidOperationException($"Building {id} not found.");
        }

        private void InsertQuality(string owner, int id, int subIndex, QualityResult quality)
        {
            foreach (var issue in quality.Issues)
            {
                Set(_issue, 0, owner); Set(_issue, 1, id); Set(_issue, 2, subIndex); Set(_issue, 3, issue.Code);
                Set(_issue, 4, SeverityNames[(byte)issue.Severity]); Set(_issue, 5, StageNames[(byte)issue.Stage]);
                Set(_issue, 6, TargetKindNames[(byte)issue.Target.Kind]); Set(_issue, 7, issue.Target.GmlId);
                Set(_issue, 8, issue.Target.SurfaceIndex); Set(_issue, 9, issue.Target.GeometryIndex);
                Set(_issue, 10, issue.Target.PosListIndex); Set(_issue, 11, issue.Target.ElementIndex);
                Set(_issue, 12, SerializeParameters(issue.Parameters)); _issue.ExecuteNonQuery();
            }
            foreach (var repair in quality.Repairs)
            {
                Set(_repair, 0, owner); Set(_repair, 1, id); Set(_repair, 2, subIndex); Set(_repair, 3, repair.Code);
                Set(_repair, 4, OutcomeNames[(byte)repair.Outcome]); Set(_repair, 5, StageNames[(byte)repair.Stage]);
                Set(_repair, 6, TargetKindNames[(byte)repair.Target.Kind]); Set(_repair, 7, repair.Target.GmlId);
                Set(_repair, 8, string.Join(',', repair.ResolvedIssueCodes));
                Set(_repair, 9, SerializeParameters(repair.Parameters)); _repair.ExecuteNonQuery();
            }
        }

        public void Dispose()
        {
            _jsonWriter.Dispose();
            _repair.Dispose(); _issue.Dispose(); _posList.Dispose(); _geometry.Dispose(); _surface.Dispose();
            _part.Dispose(); _buildingUpdate.Dispose(); _building.Dispose();
            _fileUpdate.Dispose(); _file.Dispose();
        }
    }

    public static bool WriteToSqlite(string path, out SqliteConnection connection)
    {
        connection = null!;
        try
        {
            if (File.Exists(path)) File.Delete(path);
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            };
            connection = new SqliteConnection(builder.ToString()); connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                // Die sichtbare Datenbank entsteht erst nach einem vollständig erfolgreichen Lauf
                // durch atomisches Umbenennen der Temp-Datei. Für diese wegwerfbare Arbeitsdatei
                // sind persistentes Journal und synchrone Flushes daher nicht erforderlich.
                pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA journal_mode=MEMORY; PRAGMA synchronous=OFF";
                pragma.ExecuteNonQuery();
            }
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = Schema; command.ExecuteNonQuery();
            command.CommandText = "insert into SurfaceTypes(Id,Name) values(@id,@name)";
            var id = command.Parameters.Add("@id", SqliteType.Integer); var name = command.Parameters.Add("@name", SqliteType.Text);
            foreach (var type in Enum.GetValues<SurfaceType>()) { id.Value = (int)type; name.Value = type.ToString(); command.ExecuteNonQuery(); }
            command.Parameters.Clear();
            command.CommandText = "insert into GeometryTypes(Id,Name) values(@id,@name)";
            id = command.Parameters.Add("@id", SqliteType.Integer); name = command.Parameters.Add("@name", SqliteType.Text);
            foreach (var type in Enum.GetValues<GeometryType>()) { id.Value = (int)type; name.Value = type.ToString(); command.ExecuteNonQuery(); }
            transaction.Commit(); return true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            connection?.Dispose(); connection = null!; return false;
        }
    }

    /// <summary>
    /// Schreibt die Lauf-Metadaten dieses Imports (das „Validation"-Objekt der CityGML Quality ADE,
    /// Stufe C): Tool, Version, Build-Konfiguration, Zeitstempel und vor allem die TOLERANZEN
    /// (`decimals`, point-/plane-threshold) sowie den Funktionsfilter. Ohne diese Zeile sind die
    /// QualityIssues/RepairActions einer archivierten Datenbank nicht interpretierbar -- jede
    /// Distanz-/Planaritäts-/Raster-Aussage hängt von den Toleranzen des Laufs ab. Genau EINE Zeile
    /// je Datenbank (ein Lauf erzeugt eine Datenbank); `ValidateSqlite` erzwingt das per Invariante.
    /// </summary>
    public static void WriteValidationMetadata(
        SqliteConnection connection, in Precision precision, string[] buildingFunctions,
        string inputDirectory, string toolName, string toolVersion, string configuration)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "insert into Validations(ToolName,ToolVersion,Configuration,CreatedAt,Decimals," +
            "PointThreshold,PlaneThreshold,BuildingFunctions,InputDirectory) " +
            "values(@tool,@version,@configuration,@created,@decimals,@point,@plane,@functions,@input)";
        command.Parameters.AddWithValue("@tool", toolName);
        command.Parameters.AddWithValue("@version", toolVersion);
        command.Parameters.AddWithValue("@configuration", configuration);
        command.Parameters.AddWithValue("@created",
            DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@decimals", precision.Decimals);
        command.Parameters.AddWithValue("@point", precision.PointThreshold);
        command.Parameters.AddWithValue("@plane", precision.PlaneThreshold);
        // NULL = kein Funktionsfilter (alle Gebäude eingelesen) -- unterscheidbar von einer leeren Liste.
        command.Parameters.AddWithValue("@functions", buildingFunctions.Length == 0
            ? DBNull.Value
            : string.Join(',', buildingFunctions));
        command.Parameters.AddWithValue("@input", inputDirectory);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Validation metadata insert did not affect exactly one row.");
        transaction.Commit();
    }

    /// <summary>
    /// Erstellt die nur für Abfragen benötigten Sekundärindizes gesammelt nach dem Import. Dadurch
    /// müssen sie nicht während jedes einzelnen Hierarchie-Inserts gepflegt werden.
    /// </summary>
    public static void CompleteDatabase(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = IndexSchema;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public static bool WriteToSqlite(SqliteWriteContext context, CityGmlFile file, out int id) { id = context.InsertFile(file); return true; }
    public static void CompleteCityGmlFile(SqliteWriteContext context, int id, CityGmlFile file)
        => context.CompleteFile(id, file);
    public static bool WriteToSqlite(SqliteWriteContext context, int fileId, Building building, out int id) { id = context.InsertBuilding(fileId, building); return true; }
    public static bool TryUpdateBuildingValidity(SqliteWriteContext context, int id, bool valid, string log) { context.UpdateBuildingValidity(id, valid, log); return true; }

    public static bool WriteToSqlite(in Precision precision, SqliteWriteContext context, int buildingId, BuildingPart part)
    {
        if (!part.HasValidLayout()) throw new InvalidOperationException("BuildingPart has inconsistent geometry offsets.");
        return WritePartAndGeometry(in precision, context, buildingId, part);
    }

    /// <summary>
    /// Schreibt einen fehlerhaften Analysepfad. Auch bei inkonsistentem Geometrie-Layout bleibt der
    /// BuildingPart-Datensatz mit Quality-Issues erhalten; nur die nicht sicher adressierbaren
    /// Kindgeometrien werden dann ausgelassen.
    /// </summary>
    public static bool WriteInvalidToSqlite(
        in Precision precision, SqliteWriteContext context, int buildingId, BuildingPart part)
    {
        if (part.IsValid)
            throw new InvalidOperationException("Invalid export path requires an invalid BuildingPart.");
        if (!part.HasValidLayout())
        {
            context.InsertPart(buildingId, part);
            return true;
        }
        return WritePartAndGeometry(in precision, context, buildingId, part);
    }

    private static bool WritePartAndGeometry(
        in Precision precision, SqliteWriteContext context, int buildingId, BuildingPart part)
    {
        int partId = context.InsertPart(buildingId, part);
        for (int surfaceIndex = 0; surfaceIndex < part.Surfaces.Length; surfaceIndex++)
        {
            var surface = part.Surfaces[surfaceIndex];
            int surfaceId = context.InsertSurface(partId, surface);
            int geometryId = context.InsertGeometry(surfaceId, surface.Geometry);
            var posLists = surface.Geometry.PosLists;
            int posListStart = part.SurfacePosListIndices[surfaceIndex];
            for (int localPosList = 0; localPosList < posLists.Length; localPosList++)
            {
                int globalPosList = posListStart + localPosList;
                int pointStart = part.PosListPointIndices[globalPosList];
                int pointEnd = part.PosListPointIndices[globalPosList + 1];
                context.InsertPosList(geometryId, localPosList, posLists[localPosList],
                    FormatPosList(in precision, part.Points.Span.Slice(pointStart, pointEnd - pointStart), part.Anchor));
            }
        }
        return true;
    }

    private static string FormatPosList(in Precision precision,
        ReadOnlySpan<System.Runtime.Intrinsics.Vector256<double>> points,
        System.Runtime.Intrinsics.Vector256<double> anchor)
    {
        if (points.IsEmpty) return string.Empty;
        var builder = new StringBuilder((points.Length + 1) * 48);
        Append(precision, points, anchor, builder);
        Append(precision, points[..1], anchor, builder);
        return builder.ToString();

        static void Append(Precision precision,
            ReadOnlySpan<System.Runtime.Intrinsics.Vector256<double>> values,
            System.Runtime.Intrinsics.Vector256<double> anchor, StringBuilder target)
        {
            Span<char> buffer = stackalloc char[384];
            foreach (var relative in values)
            {
                var point = relative + anchor;
                if (target.Length > 0) target.Append(' ');
                if (!precision.TryFormatXYZ(point, buffer, out int charsWritten))
                    throw new InvalidOperationException("The XYZ coordinate exceeds the formatting buffer.");
                target.Append(buffer[..charsWritten]);
            }
        }
    }
}

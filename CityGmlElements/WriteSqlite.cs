using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.Data.Sqlite;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CityGmlElements;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class AttributesJsonContext : JsonSerializerContext;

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
        create table Surfaces(Id integer primary key, SurfaceIdGml text not null,
            BuildingPartId integer not null references BuildingParts, SurfaceTypeId integer not null references SurfaceTypes,
            Attributes text, IsValid integer not null, Log text not null);
        create table Polygons(Id integer primary key, SurfaceId integer not null references Surfaces,
            PolygonIdGml text not null, IsValid integer not null, Log text not null);
        create table LinearRings(PolygonId integer not null references Polygons, RingIndex integer not null,
            PosList text not null, IsValid integer not null, Log text not null,
            primary key(PolygonId, RingIndex)) without rowid;
        create table QualityIssues(Id integer primary key, OwnerType text not null, OwnerId integer not null,
            OwnerSubIndex integer not null default -1, Code text not null, Severity text not null, Stage text not null,
            TargetKind text not null, TargetGmlId text, SurfaceIndex integer not null, PolygonIndex integer not null,
            RingIndex integer not null, ElementIndex integer not null, Parameters text);
        create table RepairActions(Id integer primary key, OwnerType text not null, OwnerId integer not null,
            OwnerSubIndex integer not null default -1, Code text not null, Outcome text not null, Stage text not null,
            TargetKind text not null, TargetGmlId text, ResolvedIssueCodes text, Parameters text);
        """;

    private const string IndexSchema = """
        create index Buildings_FileId_ix on Buildings(FileId);
        create index BuildingParts_BuildingId_ix on BuildingParts(BuildingId);
        create index Surfaces_BuildingPartId_ix on Surfaces(BuildingPartId);
        create index Polygons_SurfaceId_ix on Polygons(SurfaceId);
        create index QualityIssues_Owner_ix on QualityIssues(OwnerType, OwnerId, OwnerSubIndex);
        create index RepairActions_Owner_ix on RepairActions(OwnerType, OwnerId, OwnerSubIndex);
        """;

    private static object SerializeAttributes(Dictionary<string, string> attributes) => attributes.Count == 0
        ? DBNull.Value : JsonSerializer.Serialize(attributes, AttributesJsonContext.Default.DictionaryStringString);

    private static string SerializeParameters(QualityParameter[] parameters)
    {
        if (parameters.Length == 0) return string.Empty;
        var values = new Dictionary<string, string>(parameters.Length, StringComparer.Ordinal);
        foreach (var parameter in parameters) values[parameter.Name] = parameter.Value;
        return JsonSerializer.Serialize(values, AttributesJsonContext.Default.DictionaryStringString);
    }

    public sealed class SqliteWriteContext : IDisposable
    {
        private readonly SqliteCommand _file;
        private readonly SqliteCommand _fileUpdate;
        private readonly SqliteCommand _building;
        private readonly SqliteCommand _buildingUpdate;
        private readonly SqliteCommand _part;
        private readonly SqliteCommand _surface;
        private readonly SqliteCommand _polygon;
        private readonly SqliteCommand _ring;
        private readonly SqliteCommand _issue;
        private readonly SqliteCommand _repair;

        public SqliteWriteContext(SqliteConnection connection, SqliteTransaction transaction)
        {
            _file = Prepare(connection, transaction,
                "insert into CityGmlFiles(Filename,IsValid,Log) values(@name,@valid,@log) returning Id",
                ("@name", SqliteType.Text), ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _fileUpdate = Prepare(connection, transaction,
                "update CityGmlFiles set IsValid=@valid,Log=@log where Id=@id",
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text), ("@id", SqliteType.Integer));
            _building = Prepare(connection, transaction,
                "insert into Buildings(BuildingIdGml,FileId,Attributes,IsValid,Log) values(@gml,@parent,@attributes,@valid,@log) returning Id",
                ("@gml", SqliteType.Text), ("@parent", SqliteType.Integer), ("@attributes", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _buildingUpdate = Prepare(connection, transaction,
                "update Buildings set IsValid=@valid,Log=@log where Id=@id",
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text), ("@id", SqliteType.Integer));
            _part = Prepare(connection, transaction,
                "insert into BuildingParts(PartIdGml,BuildingId,Attributes,IsValid,Log) values(@gml,@parent,@attributes,@valid,@log) returning Id",
                ("@gml", SqliteType.Text), ("@parent", SqliteType.Integer), ("@attributes", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _surface = Prepare(connection, transaction,
                "insert into Surfaces(SurfaceIdGml,BuildingPartId,SurfaceTypeId,Attributes,IsValid,Log) values(@gml,@parent,@type,@attributes,@valid,@log) returning Id",
                ("@gml", SqliteType.Text), ("@parent", SqliteType.Integer), ("@type", SqliteType.Integer),
                ("@attributes", SqliteType.Text), ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _polygon = Prepare(connection, transaction,
                "insert into Polygons(SurfaceId,PolygonIdGml,IsValid,Log) values(@parent,@gml,@valid,@log) returning Id",
                ("@parent", SqliteType.Integer), ("@gml", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _ring = Prepare(connection, transaction,
                "insert into LinearRings(PolygonId,RingIndex,PosList,IsValid,Log) values(@parent,@index,@pos,@valid,@log)",
                ("@parent", SqliteType.Integer), ("@index", SqliteType.Integer), ("@pos", SqliteType.Text),
                ("@valid", SqliteType.Integer), ("@log", SqliteType.Text));
            _issue = Prepare(connection, transaction,
                "insert into QualityIssues(OwnerType,OwnerId,OwnerSubIndex,Code,Severity,Stage,TargetKind,TargetGmlId," +
                "SurfaceIndex,PolygonIndex,RingIndex,ElementIndex,Parameters) " +
                "values(@owner,@id,@sub,@code,@severity,@stage,@kind,@gml,@surface,@polygon,@ring,@element,@parameters)",
                ("@owner", SqliteType.Text), ("@id", SqliteType.Integer), ("@sub", SqliteType.Integer),
                ("@code", SqliteType.Text), ("@severity", SqliteType.Text), ("@stage", SqliteType.Text),
                ("@kind", SqliteType.Text), ("@gml", SqliteType.Text), ("@surface", SqliteType.Integer),
                ("@polygon", SqliteType.Integer), ("@ring", SqliteType.Integer), ("@element", SqliteType.Integer),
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

        private static int ExecuteId(SqliteCommand command) => checked((int)(long)command.ExecuteScalar()!);
        private static void Set(SqliteCommand command, string name, object? value)
            => command.Parameters[name].Value = value ?? DBNull.Value;

        public int InsertFile(CityGmlFile value)
        {
            Set(_file, "@name", value.Filename); Set(_file, "@valid", value.IsValid ? 1 : 0); Set(_file, "@log", value.Log);
            int id = ExecuteId(_file); InsertQuality("CityGmlFile", id, -1, value.Quality); return id;
        }

        public void CompleteFile(int id, CityGmlFile value)
        {
            Set(_fileUpdate, "@valid", value.IsValid ? 1 : 0);
            Set(_fileUpdate, "@log", value.Log);
            Set(_fileUpdate, "@id", id);
            if (_fileUpdate.ExecuteNonQuery() != 1)
                throw new InvalidOperationException($"CityGmlFile {id} not found.");
            InsertQuality("CityGmlFile", id, -1, value.Quality);
        }

        public int InsertBuilding(int parent, Building value)
        {
            Set(_building, "@gml", value.GmlId); Set(_building, "@parent", parent);
            Set(_building, "@attributes", SerializeAttributes(value.Attributes)); Set(_building, "@valid", value.IsValid ? 1 : 0);
            Set(_building, "@log", value.Log); int id = ExecuteId(_building); InsertQuality("Building", id, -1, value.Quality); return id;
        }

        public int InsertPart(int parent, BuildingPart value)
        {
            Set(_part, "@gml", value.PartGmlId); Set(_part, "@parent", parent);
            Set(_part, "@attributes", SerializeAttributes(value.Attributes)); Set(_part, "@valid", value.IsValid ? 1 : 0);
            Set(_part, "@log", value.Quality.ToLogString()); int id = ExecuteId(_part); InsertQuality("BuildingPart", id, -1, value.Quality); return id;
        }

        public int InsertSurface(int parent, Surface value)
        {
            Set(_surface, "@gml", value.GmlId); Set(_surface, "@parent", parent); Set(_surface, "@type", (int)value.SurfaceType);
            Set(_surface, "@attributes", SerializeAttributes(value.Attributes)); Set(_surface, "@valid", value.Quality.IsValid ? 1 : 0);
            Set(_surface, "@log", value.Quality.ToLogString()); int id = ExecuteId(_surface); InsertQuality("Surface", id, -1, value.Quality); return id;
        }

        public int InsertPolygon(int parent, Polygon value)
        {
            Set(_polygon, "@parent", parent); Set(_polygon, "@gml", value.GmlId); Set(_polygon, "@valid", value.Quality.IsValid ? 1 : 0);
            Set(_polygon, "@log", value.Quality.ToLogString()); int id = ExecuteId(_polygon); InsertQuality("Polygon", id, -1, value.Quality); return id;
        }

        public void InsertRing(int parent, int index, LinearRing value, string posList)
        {
            Set(_ring, "@parent", parent); Set(_ring, "@index", index); Set(_ring, "@pos", posList);
            Set(_ring, "@valid", value.Quality.IsValid ? 1 : 0); Set(_ring, "@log", value.Quality.ToLogString());
            _ring.ExecuteNonQuery(); InsertQuality("LinearRing", parent, index, value.Quality);
        }

        public void UpdateBuildingValidity(int id, bool valid, string log)
        {
            Set(_buildingUpdate, "@valid", valid ? 1 : 0); Set(_buildingUpdate, "@log", log); Set(_buildingUpdate, "@id", id);
            if (_buildingUpdate.ExecuteNonQuery() != 1) throw new InvalidOperationException($"Building {id} not found.");
        }

        private void InsertQuality(string owner, int id, int subIndex, QualityResult quality)
        {
            foreach (var issue in quality.Issues)
            {
                Set(_issue, "@owner", owner); Set(_issue, "@id", id); Set(_issue, "@sub", subIndex); Set(_issue, "@code", issue.Code);
                Set(_issue, "@severity", issue.Severity.ToString()); Set(_issue, "@stage", issue.Stage.ToString());
                Set(_issue, "@kind", issue.Target.Kind.ToString()); Set(_issue, "@gml", issue.Target.GmlId);
                Set(_issue, "@surface", issue.Target.SurfaceIndex); Set(_issue, "@polygon", issue.Target.PolygonIndex);
                Set(_issue, "@ring", issue.Target.RingIndex); Set(_issue, "@element", issue.Target.ElementIndex);
                Set(_issue, "@parameters", SerializeParameters(issue.Parameters)); _issue.ExecuteNonQuery();
            }
            foreach (var repair in quality.Repairs)
            {
                Set(_repair, "@owner", owner); Set(_repair, "@id", id); Set(_repair, "@sub", subIndex); Set(_repair, "@code", repair.Code);
                Set(_repair, "@outcome", repair.Outcome.ToString()); Set(_repair, "@stage", repair.Stage.ToString());
                Set(_repair, "@kind", repair.Target.Kind.ToString()); Set(_repair, "@gml", repair.Target.GmlId);
                Set(_repair, "@resolved", string.Join(',', repair.ResolvedIssueCodes));
                Set(_repair, "@parameters", SerializeParameters(repair.Parameters)); _repair.ExecuteNonQuery();
            }
        }

        public void Dispose()
        {
            _repair.Dispose(); _issue.Dispose(); _ring.Dispose(); _polygon.Dispose(); _surface.Dispose();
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
            transaction.Commit(); return true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            connection?.Dispose(); connection = null!; return false;
        }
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
        int globalPolygon = 0;
        foreach (var surface in part.Surfaces)
        {
            int surfaceId = context.InsertSurface(partId, surface);
            foreach (var polygon in surface.Polygons)
            {
                int polygonId = context.InsertPolygon(surfaceId, polygon);
                int globalRingStart = part.PolygonRingIndices[globalPolygon];
                for (int localRing = 0; localRing < polygon.LinearRings.Length; localRing++)
                {
                    int globalRing = globalRingStart + localRing;
                    int pointStart = part.RingPointIndices[globalRing];
                    int pointEnd = part.RingPointIndices[globalRing + 1];
                    context.InsertRing(polygonId, localRing, polygon.LinearRings[localRing],
                        FormatPosList(in precision, part.Points.AsSpan(pointStart, pointEnd - pointStart), part.Anchor));
                }
                globalPolygon++;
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

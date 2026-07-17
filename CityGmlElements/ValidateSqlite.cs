using Microsoft.Data.Sqlite;

namespace CityGmlElements;

/// <summary>Read-only Integritätsprüfung für eine vollständig erzeugte CityGmlHealer-Datenbank.</summary>
public static class ValidateSqlite
{
    public static bool TryValidate(string path, out SqliteValidationResult result)
    {
        result = null!;
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();

            string integrity = ExecuteText(connection, "pragma integrity_check");
            var violations = new DatabaseInvariantViolation[]
            {
                Count(connection, "ForeignKeyViolation",
                    "select count(*) from pragma_foreign_key_check"),
                Count(connection, "ValidBuildingWithoutPart",
                    "select count(*) from Buildings b where b.IsValid=1 and not exists " +
                    "(select 1 from BuildingParts p where p.BuildingId=b.Id)"),
                Count(connection, "ValidBuildingWithInvalidPart",
                    "select count(*) from Buildings b join BuildingParts p on p.BuildingId=b.Id " +
                    "where b.IsValid=1 and p.IsValid=0"),
                Count(connection, "InvalidBuildingWithValidPart",
                    "select count(*) from Buildings b join BuildingParts p on p.BuildingId=b.Id " +
                    "where b.IsValid=0 and p.IsValid=1"),
                Count(connection, "InvalidPartWithValidSurface",
                    "select count(*) from BuildingParts p join Surfaces s on s.BuildingPartId=p.Id " +
                    "where p.IsValid=0 and s.IsValid=1"),
                Count(connection, "InvalidSurfaceWithValidGeometry",
                    "select count(*) from Surfaces s join SurfaceGeometries g on g.SurfaceId=s.Id " +
                    "where s.IsValid=0 and g.IsValid=1"),
                Count(connection, "InvalidGeometryWithValidPosList",
                    "select count(*) from SurfaceGeometries g join PosLists p on p.SurfaceGeometryId=g.Id " +
                    "where g.IsValid=0 and p.IsValid=1"),
                // Quality ADE-"Validation"-Objekt (Stufe C): genau EINE Lauf-Metadaten-Zeile je
                // Datenbank -- ohne sie sind die Quality-Ergebnisse (Toleranzen!) nicht interpretierbar.
                Count(connection, "MissingValidationMetadata",
                    "select case when (select count(*) from Validations)=1 then 0 else 1 end"),
            };

            result = new SqliteValidationResult(
                string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase)
                    && violations.All(static violation => violation.Count == 0),
                integrity,
                ExecuteCount(connection, "select count(*) from CityGmlFiles"),
                ExecuteCount(connection, "select count(*) from Buildings"),
                ExecuteCount(connection, "select count(*) from BuildingParts"),
                ExecuteCount(connection, "select count(*) from Surfaces"),
                ExecuteCount(connection,
                    "select count(*) from SurfaceGeometries g join GeometryTypes t on t.Id=g.GeometryTypeId " +
                    "where t.Name='TriangulatedSurface'"),
                ExecuteCount(connection, "select count(*) from PosLists"),
                violations,
                null);
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            result = new SqliteValidationResult(false, "validation failed", 0, 0, 0, 0, 0, 0,
                [], exception.Message);
            return false;
        }
    }

    private static DatabaseInvariantViolation Count(
        SqliteConnection connection, string name, string sql)
        => new(name, ExecuteCount(connection, sql));

    private static long ExecuteCount(SqliteConnection connection, string sql)
        => Convert.ToInt64(ExecuteScalar(connection, sql), System.Globalization.CultureInfo.InvariantCulture);

    private static string ExecuteText(SqliteConnection connection, string sql)
        => Convert.ToString(ExecuteScalar(connection, sql), System.Globalization.CultureInfo.InvariantCulture)
            ?? string.Empty;

    private static object ExecuteScalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() ?? 0L;
    }
}

public sealed record SqliteValidationResult(
    bool IsValid,
    string IntegrityCheck,
    long CityGmlFiles,
    long Buildings,
    long BuildingParts,
    long Surfaces,
    long TriangulatedSurfaces,
    long PosLists,
    DatabaseInvariantViolation[] Violations,
    string? Error);

public sealed record DatabaseInvariantViolation(string Name, long Count);

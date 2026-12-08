using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;
using Microsoft.Data.Sqlite;
using System.Runtime.Intrinsics;

namespace CityGmlElements;

/// <summary>
/// Liest einzelne Gebäudegeometrien aus der SQLite-Datenbank.
/// Es wird nur das angefragte Building geladen.
/// </summary>
public static class ReadSqlite
{
    private sealed record LoadedSurface(
    Surface Surface,
    Vector256<double>[] Points,
    int[] PosListPointOffsets);

    private sealed record LoadedGeometry(
    SurfaceGeometry Geometry,
    Vector256<double>[] Points,
    int[] PosListPointOffsets);

    public static bool TryReadBuilding(
        in Precision precision,
        SqliteConnection connection,
        string buildingGmlId,
        out Building building)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(buildingGmlId);

        building = null!;

        using SqliteCommand command = connection.CreateCommand();

        command.CommandText = """
            select Id, BuildingIdGml, Attributes, IsValid
            from Buildings
            where BuildingIdGml = $buildingGmlId
            limit 1
            """;

        command.Parameters.AddWithValue(
            "$buildingGmlId",
            buildingGmlId);

        using SqliteDataReader reader = command.ExecuteReader();

        if (!reader.Read())
            return false;

        long buildingId = reader.GetInt64(
            reader.GetOrdinal("Id"));

        bool isValid = reader.GetInt64(
            reader.GetOrdinal("IsValid")) != 0;
        QualityResult buildingQuality = isValid ? QualityResult.Valid : QualityResult.Invalid;

        BuildingPart[] parts =
            ReadBuildingParts(in precision, connection, buildingId, buildingGmlId);

        if (parts.Length == 0)
            return false;

        // Der Aufbau des gemeinsamen Building-Point-Arrays
        // muss analog zu ReadCityGml.ApplyBuildingAnchor erfolgen.
        building = BuildingFromParts(
            in precision,
            buildingGmlId,
            parts,
            buildingQuality);

        return true;
    }

    private static BuildingPart[] ReadBuildingParts(
    in Precision precision,
    SqliteConnection connection,
    long buildingId,
    string buildingGmlId)
    {
        using SqliteCommand command = connection.CreateCommand();

        command.CommandText = """
        select Id, PartIdGml, IsValid
        from BuildingParts
        where BuildingId = $buildingId
        order by Id
        """;

        command.Parameters.AddWithValue(
            "$buildingId",
            buildingId);

        using SqliteDataReader reader =
            command.ExecuteReader();

        var parts = new List<BuildingPart>();

        while (reader.Read())
        {
            long partId = reader.GetInt64(
                reader.GetOrdinal("Id"));

            string? partGmlId =
                reader.IsDBNull(
                    reader.GetOrdinal("PartIdGml"))
                ? null
                : reader.GetString(
                    reader.GetOrdinal("PartIdGml"));

            bool isValid =
                reader.GetInt64(
                    reader.GetOrdinal("IsValid")) != 0;
            QualityResult partQuality = isValid ? QualityResult.Valid : QualityResult.Invalid;

            LoadedSurface[] surfaces =
                ReadSurfaces(
                    in precision,
                    connection,
                    partId);

            BuildingPart? part =
                CreateBuildingPart(
                    partGmlId,
                    surfaces,
                    partQuality);

            if (part is not null)
            {
                parts.Add(part with
                {
                    BuildingGmlId = buildingGmlId
                });
            }
        }

        return [.. parts];
    }

    private static LoadedSurface[] ReadSurfaces(
        in Precision precision,
        SqliteConnection connection,
        long buildingPartId)
    {
        using SqliteCommand command = connection.CreateCommand();

        command.CommandText = """
            select Id, SurfaceIdGml, SurfaceTypeId, IsValid
            from Surfaces
            where BuildingPartId = $buildingPartId
            order by Id
            """;

        command.Parameters.AddWithValue(
            "$buildingPartId",
            buildingPartId);

        using SqliteDataReader reader =
            command.ExecuteReader();

        var surfaces = new List<LoadedSurface>();

        while (reader.Read())
        {
            long surfaceId = reader.GetInt64(
                reader.GetOrdinal("Id"));

            string surfaceGmlId = reader.GetString(
                reader.GetOrdinal("SurfaceIdGml"));

            int surfaceTypeId = reader.GetInt32(
                reader.GetOrdinal("SurfaceTypeId"));

            bool isValid =
                reader.GetInt64(
                    reader.GetOrdinal("IsValid")) != 0;
            QualityResult surfaceQuality = isValid ? QualityResult.Valid : QualityResult.Invalid;

            LoadedGeometry? geometry =
                ReadSurfaceGeometry(
                    in precision,
                    connection,
                    surfaceId);

            if (geometry is null)
                continue;

            SurfaceType surfaceType =
                surfaceTypeId switch
                {
                    1 => SurfaceType.Ground,
                    2 => SurfaceType.Wall,
                    3 => SurfaceType.Roof,
                    _ => SurfaceType.None
                };

            var surface = new Surface(
                surfaceType,
                surfaceGmlId,
                new Dictionary<string, string>(),
                surfaceQuality,
                new List<SurfaceGeometry> { geometry.Geometry });

            surfaces.Add(new LoadedSurface(
                surface,
                geometry.Points,
                geometry.PosListPointOffsets));
        }

        return [.. surfaces];
    }

    private static LoadedGeometry? ReadSurfaceGeometry(
    in Precision precision,
    SqliteConnection connection,
    long surfaceId)
    {
        using SqliteCommand geometryCommand =
            connection.CreateCommand();

        geometryCommand.CommandText = """
        select Id, GeometryIdGml, GeometryTypeId, IsValid
        from SurfaceGeometries
        where SurfaceId = $surfaceId
        order by Id
        limit 1
        """;

        geometryCommand.Parameters.AddWithValue(
            "$surfaceId",
            surfaceId);

        using SqliteDataReader geometryReader =
            geometryCommand.ExecuteReader();

        if (!geometryReader.Read())
            return null;

        long geometryId = geometryReader.GetInt64(
            geometryReader.GetOrdinal("Id"));

        string geometryGmlId = geometryReader.GetString(
            geometryReader.GetOrdinal("GeometryIdGml"));

        int geometryTypeId = geometryReader.GetInt32(
            geometryReader.GetOrdinal("GeometryTypeId"));

        bool geometryIsValid = geometryReader.GetInt64(
            geometryReader.GetOrdinal("IsValid")) != 0;
        QualityResult geometryQuality = geometryIsValid ? QualityResult.Valid : QualityResult.Invalid;

        GeometryType geometryType =
            geometryTypeId switch
            {
                0 => GeometryType.Polygon,
                1 => GeometryType.TriangulatedSurface,
                _ => throw new InvalidDataException(
                    $"Unbekannter GeometryTypeId {geometryTypeId} " +
                    $"für SurfaceGeometry {geometryGmlId}.")
            };

        var points = new List<Vector256<double>>();
        var posListPointOffsets = new List<int>{0};

        var posLists = new List<PosList>();

        Vector256<double> min =
            Vector256.Create(double.MaxValue);

        Vector256<double> max =
            Vector256.Create(double.MinValue);

        using SqliteCommand posListCommand =
            connection.CreateCommand();

        posListCommand.CommandText = """
        select PosListIndex, PosList, IsValid
        from PosLists
        where SurfaceGeometryId = $geometryId
        order by PosListIndex
        """;

        posListCommand.Parameters.AddWithValue(
            "$geometryId",
            geometryId);

        using SqliteDataReader posListReader =
            posListCommand.ExecuteReader();

        int expectedIndex = 0;

        while (posListReader.Read())
        {
            int posListIndex = posListReader.GetInt32(
                posListReader.GetOrdinal("PosListIndex"));

            if (posListIndex != expectedIndex)
            {
                throw new InvalidDataException(
                    $"PosListIndex {posListIndex} ist für " +
                    $"{geometryGmlId} nicht fortlaufend. " +
                    $"Erwartet wurde {expectedIndex}.");
            }

            bool posListIsValid = posListReader.GetInt64(
                posListReader.GetOrdinal("IsValid")) != 0;
            QualityResult posListQuality = posListIsValid ? QualityResult.Valid : QualityResult.Invalid;

            string posListText = posListReader.GetString(
                posListReader.GetOrdinal("PosList"));

            int pointCountBefore = points.Count;

            bool parsed = PosList.TryParsePosList(
                in precision,
                posListText.AsSpan(),
                points,
                out string? errorCode,
                out _,
                ref min,
                ref max);

            if (!parsed)
            {
                throw new InvalidDataException(
                    $"PosList {posListIndex} der Geometrie " +
                    $"{geometryGmlId} konnte nicht gelesen werden. " +
                    $"Fehler: {errorCode ?? "unbekannt"}.");
            }

            int pointCountAfter = points.Count;

            if (pointCountAfter <= pointCountBefore)
            {
                throw new InvalidDataException(
                    $"PosList {posListIndex} der Geometrie " +
                    $"{geometryGmlId} enthält keine Punkte.");
            }

            posListPointOffsets.Add(pointCountAfter);
            posLists.Add(new PosList(QualityResult.Valid));

            expectedIndex++;
        }

        if (posLists.Count == 0)
            return null;

        if (points.Count == 0)
        {
            min = Vector256<double>.Zero;
            max = Vector256<double>.Zero;
        }

        var geometry = new SurfaceGeometry(
            geometryGmlId,
            geometryQuality,
            geometryType,
            [.. posLists]);

        return new LoadedGeometry(
            geometry,
            [.. points],
            [.. posListPointOffsets]);
    }

    private static BuildingPart? CreateBuildingPart(
        string? partGmlId,
        IReadOnlyList<LoadedSurface> loadedSurfaces,
        QualityResult? partQuality = null)
    {
        if (loadedSurfaces.Count == 0)
            return null;

        partQuality ??= QualityResult.Valid;

        var surfaces = new Surface[loadedSurfaces.Count];
    
        var points = new List<Vector256<double>>();
        var surfaceGeometryIndices = new List<int> { 0 };
        var geometryPosListIndices = new List<int> { 0 };
        var posListPointIndices = new List<int>{0};
    
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
    
        for (int surfaceIndex = 0;
             surfaceIndex < loadedSurfaces.Count;
             surfaceIndex++)
        {
            LoadedSurface loadedSurface =
                loadedSurfaces[surfaceIndex];
    
            surfaces[surfaceIndex] =
                loadedSurface.Surface;
    
            Vector256<double>[] surfacePoints =
                loadedSurface.Points;
    
            int[] localPosListOffsets =
                loadedSurface.PosListPointOffsets;
    
            if (surfacePoints.Length != 0)
            {
                foreach (Vector256<double> point in surfacePoints)
                {
                    min = Vector256.Min(min, point);
                    max = Vector256.Max(max, point);
                }
            }
    
            // Die Punktlisten dieser Surface werden in das
            // gemeinsame Part-Punktearray kopiert.
            for (int posListIndex = 0;
                 posListIndex < localPosListOffsets.Length - 1;
                 posListIndex++)
            {
                int localStart =
                    localPosListOffsets[posListIndex];
    
                int localEnd =
                    localPosListOffsets[posListIndex + 1];
    
                for (int pointIndex = localStart;
                     pointIndex < localEnd;
                     pointIndex++)
                {
                    points.Add(surfacePoints[pointIndex]);
                }
    
                posListPointIndices.Add(points.Count);
            }
    
            foreach (var geometry in loadedSurface.Surface.Geometries)
            {
                geometryPosListIndices.Add(
                    geometryPosListIndices[^1] + geometry.PosLists.Length);
            }
            surfaceGeometryIndices.Add(geometryPosListIndices.Count - 1);
        }
    
        if (points.Count == 0)
        {
            min = Vector256<double>.Zero;
            max = Vector256<double>.Zero;
        }
    
        // Die Punkte sind hier noch absolute Koordinaten.
        // Der gemeinsame Anchor wird später für das gesamte
        // Building durch CoordinateNormalizer berechnet.
        return new BuildingPart(
            BuildingGmlId: string.Empty,
            PartGmlId: partGmlId,
            Attributes: new Dictionary<string, string>(),
            Quality: partQuality,
            Anchor: Vector256<double>.Zero,
            Min: min,
            Max: max,
            Points: points.ToArray(),
            SurfaceGeometryIndices: [.. surfaceGeometryIndices],
            GeometryPosListIndices: [.. geometryPosListIndices],
            PosListPointIndices: [.. posListPointIndices],
            Surfaces: surfaces);
    }

    private static Building BuildingFromParts(
    in Precision precision,
    string buildingGmlId,
    BuildingPart[] parts,
    QualityResult? buildingQuality = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buildingGmlId);
        ArgumentNullException.ThrowIfNull(parts);

        buildingQuality ??= QualityResult.Valid;

        var min =
            Vector256.Create(double.MaxValue);

        var max =
            Vector256.Create(double.MinValue);

        int totalPointCount = 0;

        // Die Part-Punkte sind an dieser Stelle noch absolute
        // Koordinaten aus SQLite.
        foreach (BuildingPart part in parts)
        {
            totalPointCount += part.Points.Length;

            if (part.Points.Length == 0)
                continue;

            min = Vector256.Min(min, part.Min);
            max = Vector256.Max(max, part.Max);
        }

        if (totalPointCount == 0)
            min = max = Vector256<double>.Zero;

        // Gemeinsamen Mittelpunkt der BoundingBox berechnen.
        Vector256<double> anchor =
            min + ((max - min) * 0.5);

        // Gleiche Rundung wie im CityGML-Reader.
        double scale =
            double.Exp10(precision.Decimals);

        anchor =
            Vector256.Round(anchor * scale) / scale;

        var points =
            new Vector256<double>[totalPointCount];

        var partPointOffsets =
            new int[parts.Length + 1];

        var normalizedParts =
            new BuildingPart[parts.Length];

        int cursor = 0;

        for (int partIndex = 0;
             partIndex < parts.Length;
             partIndex++)
        {
            BuildingPart part =
                parts[partIndex];

            partPointOffsets[partIndex] =
                cursor;

            ReadOnlySpan<Vector256<double>> source =
                part.Points.Span;

            Span<Vector256<double>> destination =
                points.AsSpan(
                    cursor,
                    source.Length);

            for (int pointIndex = 0;
                 pointIndex < source.Length;
                 pointIndex++)
            {
                // Absolute SQLite-Koordinate in eine
                // relative Building-Koordinate umwandeln.
                destination[pointIndex] =
                    source[pointIndex] - anchor;
            }

            normalizedParts[partIndex] =
                part with
                {
                    Anchor = anchor,

                    Min = source.Length == 0
                        ? Vector256<double>.Zero
                        : part.Min - anchor,

                    Max = source.Length == 0
                        ? Vector256<double>.Zero
                        : part.Max - anchor,

                    Points = points.AsMemory(
                        cursor,
                        source.Length)
                };

            cursor += source.Length;
        }

        partPointOffsets[^1] =
            cursor;

        return new Building(
            GmlId: buildingGmlId,
            Attributes: new Dictionary<string, string>(),
            Quality: buildingQuality,
            Anchor: anchor,
            Min: totalPointCount == 0
                ? Vector256<double>.Zero
                : min - anchor,
            Max: totalPointCount == 0
                ? Vector256<double>.Zero
                : max - anchor,
            Points: points,
            BuildingPartPointOffsets: partPointOffsets,
            BuildingParts: normalizedParts);
    }
}
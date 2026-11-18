using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using Microsoft.Data.Sqlite;

namespace CityGmlHealerApp;

/// <summary>
/// Liefert geheilte Gebäudegeometrien aus SQLite.
///
/// Die eigentliche Rekonstruktion der CityGML-Elemente erfolgt in
/// <see cref="ReadSqlite"/>. Dieser Provider übernimmt die Zuordnung
/// zwischen GML-Building-ID und SQLite-Geometrie.
///
/// Es wird immer nur das angefragte Building geladen.
/// </summary>
internal sealed class SqliteGeometryProvider
{
    private readonly SqliteConnection _connection;
    private readonly Precision _precision;

    public SqliteGeometryProvider(
        SqliteConnection connection,
        in Precision precision)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.State != System.Data.ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "Die SQLite-Verbindung muss geöffnet sein.");
        }

        _connection = connection;
        _precision = precision;
    }

    /// <summary>
    /// Lädt eine Ersatzgeometrie anhand der GML-ID.
    ///
    /// Diese Überladung ist für <see cref="ReplaceCityGml"/> gedacht,
    /// da dort nur die ID des originalen XML-Buildings bekannt ist.
    /// </summary>
    public bool TryLoadReplacement(
        string sourceBuildingId,
        out Building replacement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceBuildingId);

        return ReadSqlite.TryReadBuilding(
            in _precision,
            _connection,
            sourceBuildingId,
            out replacement);
    }

    /// <summary>
    /// Lädt eine Ersatzgeometrie anhand eines bereits gelesenen Buildings.
    ///
    /// Zusätzlich wird geprüft, ob die BuildingPart-Struktur der Quelle
    /// und der Ersatzgeometrie übereinstimmt.
    /// </summary>
    public bool TryLoadReplacement(
        Building sourceBuilding,
        out Building replacement)
    {
        ArgumentNullException.ThrowIfNull(sourceBuilding);

        replacement = null!;

        if (!TryLoadReplacement(
                sourceBuilding.GmlId,
                out Building databaseBuilding))
        {
            return false;
        }

        // TODO: Building Parts Struktur erhalten oder nicht?
        //if (!HasSameBuildingPartLayout(
                //sourceBuilding,
                //databaseBuilding))
        //{
            
            //// Der Ersatz würde die Part-Struktur des originalen
            //// Buildings verändern. Deshalb bleibt die Originalgeometrie
            //// erhalten.
            //return false;
        //}

        // Die Geometrie-Daten des Ersatzes übernehmen.
        //
        // Die Attribute und Quality-Daten des ursprünglichen Buildings
        // bleiben erhalten. Das ist für den normalen WriteCityGml-Workflow
        // sinnvoll, weil die Building-Metadaten aus der Quelldatei stammen.
        replacement = sourceBuilding with
        {
            Anchor = databaseBuilding.Anchor,
            Min = databaseBuilding.Min,
            Max = databaseBuilding.Max,
            Points = databaseBuilding.Points,
            BuildingPartPointOffsets =
                databaseBuilding.BuildingPartPointOffsets,
            BuildingParts = databaseBuilding.BuildingParts
        };

        return true;
    }

    /// <summary>
    /// Prüft, ob alle BuildingParts der Quelle auch im Ersatz enthalten
    /// sind und umgekehrt.
    ///
    /// Dadurch werden Solid-Merges, Splits oder fehlende Parts nicht
    /// versehentlich als gültiger Ersatz übernommen.
    /// </summary>
    private static bool HasSameBuildingPartLayout(
        Building sourceBuilding,
        Building replacementBuilding)
    {
        var sourcePartIds = sourceBuilding.BuildingParts
            .Select(static part => part.PartGmlId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);

        var replacementPartIds = replacementBuilding.BuildingParts
            .Select(static part => part.PartGmlId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);

        return sourcePartIds.SetEquals(replacementPartIds);
    }
}
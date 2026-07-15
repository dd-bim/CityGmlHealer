using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;

using System;
using System.Globalization;
using System.IO;

namespace citygml2sqlite;

internal class Program
{
    /// <summary>
    /// Einstiegspunkt: liest alle CityGML-Dateien aus einem Ordner ein, versucht jedes darin
    /// enthaltene <see cref="CityGmlElements.Elements.BuildingPart"/> zu heilen und schreibt das
    /// Ergebnis in eine neu angelegte SQLite-Datenbank (<c>BuildingParts.db</c> im Eingabeordner).
    /// Fehlerbehandlung ist dreistufig: pro Datei (siehe innere <c>try/catch</c> in der
    /// Dateischleife), pro Verarbeitungsphase (Datenbank/Batch) und als letzte Absicherung für
    /// den gesamten Lauf – so bricht eine einzelne fehlerhafte Datei nie den kompletten Batch ab.
    /// Optional kann über <c>--functions</c> ein Funktionsfilter angegeben werden; wird er nicht
    /// übergeben, werden alle Gebäude ohne Kategorieprüfung verarbeitet.
    /// </summary>
    /// <param name="args">Kommandozeilenargumente, siehe <see cref="PrintUsage"/>.</param>
    static void Main(string[] args)
    {
        try
        {
            if (!ParseArguments(args, out var gmlFolderPath, out var decimals, out var pointThreshold, out var planeThreshold, out var buildingFunctions))
            {
                PrintUsage();
                return;
            }

            if (!Directory.Exists(gmlFolderPath))
            {
                Console.WriteLine($"Error: Directory not found: {gmlFolderPath}");
                return;
            }

#if DEBUG
            // Debug-Analysehilfe: Alte .obj/.svg-Exporte aus einem vorherigen Lauf neben der exe
            // entfernen, damit im Ordner nur die Ergebnisse des aktuellen Laufs liegen. Wird auch
            // weiter unten (processDirectory) für den .obj-Export pro geheiltem BuildingPart genutzt.
            string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.obj"))
            {
                File.Delete(file);
            }
            foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.svg"))
            {
                File.Delete(file);
            }
#endif
            int sucess = 0;
            int failed = 0;
            int filesFailed = 0;

            var precision = new Precision(decimals, pointThreshold, planeThreshold);
            var dbPath = Path.Combine(gmlFolderPath, "BuildingParts.db");
            var temporaryDbPath = dbPath + ".tmp";

            if (!WriteSqlite.WriteToSqlite(temporaryDbPath, out var connection))
            {
                Console.WriteLine("Error: Failed to create SQLite database.");
                return;
            }

            Console.WriteLine($"Temporary database created at: {temporaryDbPath}");
            Console.WriteLine("Healer engine: CityGmlHealer");

            try
            {
                using (connection)
                {
                    var gmlFiles = Directory.GetFiles(gmlFolderPath, "*.gml");
                    if (gmlFiles.Length == 0)
                    {
                        Console.WriteLine($"No GML files found in: {gmlFolderPath}");
                        return;
                    }

                    Console.WriteLine($"Found {gmlFiles.Length} GML file(s).");

                    foreach (var gmlFile in gmlFiles)
                    {
                        Console.WriteLine();
                        Console.WriteLine($"Processing: {Path.GetFileName(gmlFile)}");

                        // Pro Datei abgesichert: eine einzelne fehlerhafte GML-Datei (Parse-Fehler,
                        // unerwarteter Sonderfall in Healing/DB-Schreiben) darf bei vielen Dateien im
                        // selben Lauf nicht den kompletten restlichen Batch mit abbrechen.
                        try
                        {
                            var cityGmlFile = ReadCityGml.ReadCityGmlFile(precision, gmlFile, buildingFunctions);

                            // Eine Transaktion pro Datei: schnelleres Commit-Verhalten als eine
                            // einzige Transaktion über den gesamten Batch, und bei einer Exception
                            // innerhalb dieser Datei wird durch das implizite Rollback beim
                            // Dispose (kein Commit erreicht) automatisch nichts Halbfertiges
                            // geschrieben.
                            using var transaction = connection.BeginTransaction();
                            using var writeContext = new WriteSqlite.SqliteWriteContext(connection, transaction);

                            if (!WriteSqlite.WriteToSqlite(writeContext, cityGmlFile, out var cityGmlFileSqlId))
                            {
                                Console.WriteLine($"  Warning: Failed to write CityGmlFile to database.");
                                continue;
                            }

                            Console.WriteLine($"  CityGmlFile ID: {cityGmlFileSqlId}");

                            // Process each building
                            foreach (var building in cityGmlFile.Buildings)
                            {
#if DEBUG
                                Console.WriteLine($"  Building: {building.GmlId}");
#endif

                                if (!WriteSqlite.WriteToSqlite(writeContext, cityGmlFileSqlId, building, out var buildingSqlId))
                                {
                                    Console.WriteLine($"    Warning: Failed to write Building to database.");
                                    continue;
                                }

                                // Nur erfolgreich geheilte BuildingParts werden geschrieben. Alles,
                                // was schiefgeht (bereits beim Einlesen ungültig oder Heilung
                                // fehlgeschlagen), wird stattdessen im Log des Building-Datensatzes
                                // gesammelt und dieser am Ende als ungültig markiert.
                                var failureMessages = new List<string>();

                                foreach (var buildingPart in building.BuildingParts)
                                {
                                    string partLabel = buildingPart.PartGmlId ?? "unknown";

                                    if (!buildingPart.IsValid)
                                    {
#if DEBUG
                                        Console.WriteLine($"    Skipping invalid BuildingPart: {partLabel} ({buildingPart.Quality.ToLogString()})");
#endif
                                        failureMessages.Add($"BuildingPart {partLabel}: invalid before healing ({buildingPart.Quality.ToLogString()}).");
                                        WriteSqlite.WriteToSqlite(in precision, writeContext, buildingSqlId, buildingPart);
                                        continue;
                                    }

                                    // Der Healer kann ein BuildingPart in mehrere, sich hoechstens
                                    // an einzelnen Kanten beruehrende Solids aufteilen (z. B. Haupthaus
                                    // + Anbau) -- daher liefert er ein Array.
                                    bool healed = CityGmlHealer.Healer.TryHeal(
                                        precision, cityGmlFileSqlId, buildingSqlId, buildingPart, out BuildingPart[] healedParts);

                                    if (!healed)
                                    {
#if DEBUG
                                        Console.WriteLine($"    Healing BuildingPart: {partLabel}... ✗ Failed");
#endif
                                        failed++;
                                        failureMessages.Add($"BuildingPart {partLabel}: healing failed.");
                                        var healingIssue = new CityGmlElements.Quality.QualityIssue(
                                            CityGmlElements.Quality.QualityCodes.HealingFailed,
                                            CityGmlElements.Quality.QualitySeverity.Error,
                                            CityGmlElements.Quality.QualityStage.Healing,
                                            new CityGmlElements.Quality.GeometryTarget(
                                                CityGmlElements.Quality.GeometryTargetKind.BuildingPart, partLabel),
                                            []);
                                        var failedPart = buildingPart with
                                        {
                                            Quality = new CityGmlElements.Quality.QualityResult(
                                                CityGmlElements.Quality.ValidationStatus.Failed,
                                                [.. buildingPart.Quality.Issues, healingIssue],
                                                buildingPart.Quality.Repairs),
                                        };
                                        WriteSqlite.WriteToSqlite(in precision, writeContext, buildingSqlId, failedPart);
                                        continue;
                                    }

                                    sucess++;
                                    foreach (var healedPart in healedParts)
                                    {
#if DEBUG
                                        Console.WriteLine(healedParts.Length > 1
                                            ? $"    Healing BuildingPart: {partLabel}... ✓ Success (Solid {Array.IndexOf(healedParts, healedPart) + 1}/{healedParts.Length})"
                                            : $"    Healing BuildingPart: {partLabel}... ✓ Success");
                                        // Zur Analyse: die reduzierten (geheilten/deduplizierten) Koordinaten
                                        // jedes erfolgreichen BuildingPart als OBJ neben die exe schreiben.
                                        healedPart.WriteObj(processDirectory, "healed");
#endif

                                        if (!WriteSqlite.WriteToSqlite(in precision, writeContext, buildingSqlId, healedPart))
                                        {
                                            Console.WriteLine($"      Error: Failed to write BuildingPart to database.");
                                            failureMessages.Add($"BuildingPart {partLabel}: failed to write to database.");
                                        }
                                    }
                                }

                                if (failureMessages.Count > 0)
                                {
                                    string combinedLog = building.Log.Length > 0
                                        ? $"{building.Log}; {string.Join("; ", failureMessages)}"
                                        : string.Join("; ", failureMessages);

                                    if (!WriteSqlite.TryUpdateBuildingValidity(writeContext, buildingSqlId, false, combinedLog))
                                    {
                                        Console.WriteLine($"    Warning: Failed to update Building validity in database.");
                                    }
                                }
                            }

                            transaction.Commit();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"  Error: Failed to process file {Path.GetFileName(gmlFile)}: {ex.Message}");
                            filesFailed++;
                        }
                    }
                }

                // Erst eine vollständig geschlossene Datenbank ersetzt den letzten erfolgreichen
                // Lauf. Bei einem Prozessabbruch bleibt BuildingParts.db dadurch unverändert.
                File.Move(temporaryDbPath, dbPath, overwrite: true);

                Console.WriteLine();
                Console.WriteLine("Processing completed successfully.");
                Console.WriteLine($"Database created at: {dbPath}");
                Console.WriteLine($"  Total BuildingParts healed successfully: {sucess}");
                Console.WriteLine($"  Total BuildingParts failed to heal: {failed}");
                if (sucess + failed > 0)
                {
                    Console.WriteLine($"  Relative BuildingParts failed: {failed * 100.0 / (sucess + failed):F2}%");
                }
                if (filesFailed > 0)
                {
                    Console.WriteLine($"  Total GML files skipped due to errors: {filesFailed}");
                }
#if DEBUG
                CityGmlHealer.HealerDiagnostics.PrintSummary();
#endif
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error during processing: {ex.Message}");
                if (ex.InnerException != null)
                {
                    Console.WriteLine($"Inner error: {ex.InnerException.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Fatal error: {ex.Message}");
        }
    }

    /// <summary>
    /// Wertet die Kommandozeilenargumente aus. <paramref name="args"/>[0] ist zwingend der
    /// Eingabeordner; alle weiteren Argumente sind optionale <c>--key=wert</c>-Paare, die bei
    /// ungültigem Format still auf ihren Default zurückfallen (kein Fehlerabbruch). Der optionale
    /// <c>--functions</c>-Filter wird nur angewendet, wenn er explizit übergeben wird; fehlt er,
    /// werden alle Gebäude ohne Kategorieprüfung verarbeitet.
    /// </summary>
    /// <returns><c>false</c>, wenn kein Eingabeordner angegeben wurde (dann wird die Usage-Hilfe angezeigt).</returns>
    private static bool ParseArguments(
        string[] args,
        out string gmlFolderPath,
        out int decimals,
        out double pointThreshold,
        out double planeThreshold,
        out string[] buildingFunctions)
    {
        gmlFolderPath = string.Empty;
        decimals = 3;
        pointThreshold = 0.001;
        planeThreshold = 0.001;
        buildingFunctions = [];

        if (args.Length < 1)
            return false;

        gmlFolderPath = args[0];

        for (int i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--decimals=", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(arg.AsSpan(11), out decimals))
                    decimals = 3;
            }
            else if (arg.StartsWith("--point-threshold=", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(arg.AsSpan(18), CultureInfo.InvariantCulture, out pointThreshold))
                    pointThreshold = 0.001;
            }
            else if (arg.StartsWith("--plane-threshold=", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(arg.AsSpan(18), CultureInfo.InvariantCulture, out planeThreshold))
                    planeThreshold = 0.001;
            }
            else if (arg.StartsWith("--functions=", StringComparison.OrdinalIgnoreCase))
            {
                var functionsStr = arg[12..];
                buildingFunctions = functionsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }

        return !string.IsNullOrEmpty(gmlFolderPath);
    }

    /// <summary>
    /// Gibt die Kommandozeilen-Hilfe aus (wenn <see cref="ParseArguments"/> keinen Eingabeordner findet).
    /// </summary>
    private static void PrintUsage()
    {
        Console.WriteLine("Usage: citygml2sqlite <gml-folder-path> [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --decimals=<n>              Decimal places for precision (default: 3)");
        Console.WriteLine("  --point-threshold=<n>       Point threshold (default: 0.001)");
        Console.WriteLine("  --plane-threshold=<n>       Plane threshold (default: 0.001)");
        Console.WriteLine("  --functions=<func1,func2>   Optional building function filter (comma-separated). If omitted, all buildings are processed.");
        Console.WriteLine();
        Console.WriteLine("Example:");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001 --functions=residential,commercial");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001");
    }
}

using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGMLBuildingPartHealer;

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
            if (!ParseArguments(args, out var gmlFolderPath, out var decimals, out var pointThreshold, out var planeThreshold, out var pinchEdgeThreshold, out var buildingFunctions, out var useGlobalHealer))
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

            var precision = new Precision(decimals, pointThreshold, planeThreshold, pinchEdgeThreshold);
            var dbPath = Path.Combine(gmlFolderPath, "BuildingParts.db");

            if (!WriteSqlite.WriteToSqlite(dbPath, out var connection))
            {
                Console.WriteLine("Error: Failed to create SQLite database.");
                return;
            }

            Console.WriteLine($"Database created at: {dbPath}");
            Console.WriteLine($"Healer engine: {(useGlobalHealer ? "global (CityGmlHealer, neu)" : "legacy (CityGMLBuildingPartHealer)")}");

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

                                    if (buildingPart.BuildingPartErrors != CityGmlElements.Errors.BuildingPartError.None)
                                    {
#if DEBUG
                                        Console.WriteLine($"    Skipping invalid BuildingPart: {partLabel} ({buildingPart.BuildingPartErrors})");
#endif
                                        failureMessages.Add($"BuildingPart {partLabel}: invalid before healing ({buildingPart.BuildingPartErrors}).");
                                        continue;
                                    }

                                    // Der neue Healer kann ein BuildingPart in mehrere, sich hoechstens
                                    // an einzelnen Kanten beruehrende Solids aufteilen (z. B. Haupthaus
                                    // + Anbau) -- daher liefert er ein Array. Der Alt-Healer liefert
                                    // weiterhin genau ein BuildingPart, hier zur einheitlichen
                                    // Weiterverarbeitung in ein 1-elementiges Array gepackt.
                                    BuildingPart[] healedParts;
                                    bool healed;
                                    if (useGlobalHealer)
                                    {
                                        healed = CityGmlHealer.Healer.TryHeal(precision, cityGmlFileSqlId, buildingSqlId, buildingPart, out healedParts);
                                    }
                                    else
                                    {
                                        healed = BuildingPartSolid.TryHeal(precision, cityGmlFileSqlId, buildingSqlId, buildingPart, out var healedPart);
                                        healedParts = [healedPart];
                                    }

                                    if (!healed)
                                    {
#if DEBUG
                                        Console.WriteLine($"    Healing BuildingPart: {partLabel}... ✗ Failed");
#endif
                                        failed++;
                                        failureMessages.Add($"BuildingPart {partLabel}: healing failed ({healedParts[0].BuildingPartErrors}).");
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

                                        if (!WriteSqlite.WriteToSqlite(writeContext, buildingSqlId, healedPart))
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

                Console.WriteLine();
                Console.WriteLine("Processing completed successfully.");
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
                if (useGlobalHealer)
                {
                    CityGmlHealer.HealerDiagnostics.PrintSummary();
                }
                BuildingPartSolid.Diagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.GlobalTriangleMesh.Diagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.GlobalTriangleMesh.RawMeshDiagnostics.PrintSummary();
                BuildingPartSolid.RepairDivergenceDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.Triangulation.Diagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.Triangulation.InsertDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.Triangulation.ContourDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.SurfaceCheck.FastPathDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.SurfaceCheck.ExportViaStoredTopologyDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.SurfaceCheck.TopologyExportDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.Triangulation.RehostDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.SurfaceCheck.EndgameRingDiagnostics.PrintSummary();
                CityGMLBuildingPartHealer.Topology2D.Indexed.Triangulation.FixedGridScaleDiagnostics.PrintSummary();
                BuildingPartSolid.Stufe5RefreshDiagnostics.PrintSummary();
                BuildingPartSolid.CalibrateAxisYFlipDiagnostics.PrintSummary();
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
        out double? pinchEdgeThreshold,
        out string[] buildingFunctions,
        out bool useGlobalHealer)
    {
        gmlFolderPath = string.Empty;
        decimals = 3;
        pointThreshold = 0.001;
        planeThreshold = 0.001;
        pinchEdgeThreshold = null;
        buildingFunctions = [];
        useGlobalHealer = false;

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
            else if (arg.StartsWith("--pinch-edge-threshold=", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(arg.AsSpan(24), CultureInfo.InvariantCulture, out double parsedPinchThreshold))
                    pinchEdgeThreshold = parsedPinchThreshold;
            }
            else if (arg.StartsWith("--functions=", StringComparison.OrdinalIgnoreCase))
            {
                var functionsStr = arg[12..];
                buildingFunctions = functionsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            else if (arg.StartsWith("--healer=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg[9..];
                useGlobalHealer = value.Equals("global", StringComparison.OrdinalIgnoreCase);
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
        Console.WriteLine("  --pinch-edge-threshold=<n>  Kanten-Pinch-Kollaps-Schwelle (default: point-threshold * 4)");
        Console.WriteLine("  --functions=<func1,func2>   Optional building function filter (comma-separated). If omitted, all buildings are processed.");
        Console.WriteLine("  --healer=<legacy|global>    Healer engine to use (default: legacy). 'global' selects the new CityGmlHealer library.");
        Console.WriteLine();
        Console.WriteLine("Example:");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001 --functions=residential,commercial");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001");
    }
}

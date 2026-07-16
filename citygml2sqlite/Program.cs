using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;
using CityGmlHealer;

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
            if (!ParseArguments(args, out var gmlFolderPath, out var decimals, out var pointThreshold,
                out var planeThreshold, out var buildingFunctions, out var metricsPath,
                out bool verifyDatabase, out bool writeObj))
            {
                PrintUsage();
                Environment.ExitCode = 2;
                return;
            }

            if (!Directory.Exists(gmlFolderPath))
            {
                Console.WriteLine($"Error: Directory not found: {gmlFolderPath}");
                Environment.ExitCode = 2;
                return;
            }

            var metrics = metricsPath is null ? null : new RunMetrics();

            // Analyse-OBJs gehoeren zum jeweiligen GML-Batch und werden in beiden Build-Versionen
            // erzeugt. Der Ordner enthaelt danach ausschliesslich Dateien des aktuellen Laufs.
            using (metrics?.Measure(BatchPhase.Cleanup) ?? default)
            {
                foreach (var file in Directory.EnumerateFiles(gmlFolderPath, "*.obj"))
                    File.Delete(file);
#if DEBUG
                string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
                foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.obj"))
                    File.Delete(file);
                foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.svg"))
                    File.Delete(file);
#endif
            }
            int sucess = 0;
            int failed = 0;
            int filesFailed = 0;

            var precision = new Precision(decimals, pointThreshold, planeThreshold);
            var dbPath = Path.Combine(gmlFolderPath, "BuildingParts.db");
            var temporaryDbPath = dbPath + ".tmp";

            Microsoft.Data.Sqlite.SqliteConnection connection;
            bool databaseCreated;
            using (metrics?.Measure(BatchPhase.DatabaseSetup) ?? default)
            {
                // Eine vorhandene Ergebnis- oder Temporaerdatenbank wird immer verworfen; dieser Lauf
                // darf niemals unbemerkt Daten eines frueheren Laufs weitertragen.
                if (File.Exists(dbPath)) File.Delete(dbPath);
                if (File.Exists(temporaryDbPath)) File.Delete(temporaryDbPath);
                databaseCreated = WriteSqlite.WriteToSqlite(temporaryDbPath, out connection);
            }
            if (!databaseCreated)
            {
                Console.WriteLine("Error: Failed to create SQLite database.");
                Environment.ExitCode = 1;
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
                        Environment.ExitCode = 1;
                        return;
                    }

                    Console.WriteLine($"Found {gmlFiles.Length} GML file(s).");

                    foreach (var gmlFile in gmlFiles)
                    {
                        metrics?.RecordFile(new FileInfo(gmlFile).Length);
                        Console.WriteLine();
                        Console.WriteLine($"Processing: {Path.GetFileName(gmlFile)}");

                        // Pro Datei abgesichert: eine einzelne fehlerhafte GML-Datei (Parse-Fehler,
                        // unerwarteter Sonderfall in Healing/DB-Schreiben) darf bei vielen Dateien im
                        // selben Lauf nicht den kompletten restlichen Batch mit abbrechen.
                        try
                        {
                            bool fileSucceeded = ProcessFile(in precision, connection, gmlFile,
                                gmlFolderPath, buildingFunctions, metrics, writeObj,
                                out int fileSucceededParts, out int fileFailedParts);
                            if (fileSucceeded)
                            {
                                sucess += fileSucceededParts;
                                failed += fileFailedParts;
                            }
                            else
                            {
                                filesFailed++;
                                if (metrics is not null) metrics.FailedGmlFiles++;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"  Error: Failed to process file {Path.GetFileName(gmlFile)}: {ex.Message}");
                            filesFailed++;
                            if (metrics is not null) metrics.FailedGmlFiles++;
                        }
                    }

                    using (metrics?.Measure(BatchPhase.DatabaseFinalize) ?? default)
                        WriteSqlite.CompleteDatabase(connection);
                }

                // Die alte Datenbank wurde zu Beginn bewusst entfernt. Nur eine vollstaendig
                // geschlossene temporaere Datenbank wird zum sichtbaren Endergebnis.
                using (metrics?.Measure(BatchPhase.DatabaseSetup) ?? default)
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
                if (metrics is not null && metricsPath is not null)
                {
#if DEBUG
                    const string configuration = "Debug";
#else
                    const string configuration = "Release";
#endif
                    metrics.Write(metricsPath,
                        new BenchmarkSettings(gmlFolderPath, configuration, decimals,
                            pointThreshold, planeThreshold, buildingFunctions), dbPath);
                    Console.WriteLine($"  Metrics written to: {metricsPath}");
                }
                if (verifyDatabase)
                {
                    if (!ValidateSqlite.TryValidate(dbPath, out var validation) || !validation.IsValid)
                    {
                        Console.WriteLine($"  Database verification: FAILED ({validation.Error ?? validation.IntegrityCheck})");
                        foreach (var violation in validation.Violations)
                            if (violation.Count != 0)
                                Console.WriteLine($"    {violation.Name}: {violation.Count}");
                        Environment.ExitCode = 1;
                    }
                    else
                    {
                        Console.WriteLine("  Database verification: OK");
                        Console.WriteLine($"    Buildings={validation.Buildings}, BuildingParts={validation.BuildingParts}, Surfaces={validation.Surfaces} (davon {validation.TriangulatedSurfaces} trianguliert), PosLists={validation.PosLists}");
                    }
                }
                if (filesFailed > 0)
                    Environment.ExitCode = 1;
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
                Environment.ExitCode = 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Fatal error: {ex.Message}");
            Environment.ExitCode = 1;
        }
    }

    internal static bool ProcessFile(in Precision precision,
        Microsoft.Data.Sqlite.SqliteConnection connection, string gmlFile, string outputFolder,
        string[] buildingFunctions, RunMetrics? metrics, bool writeObj,
        out int succeededParts, out int failedParts)
    {
        succeededParts = 0;
        failedParts = 0;

        bool opened;
        ReadCityGml.BuildingReader reader;
        CityGmlFile fileHeader;
        using (metrics?.Measure(BatchPhase.ReadCityGml) ?? default)
            opened = ReadCityGml.TryOpenCityGmlFile(in precision, gmlFile,
                buildingFunctions, out reader, out fileHeader);
        if (!opened)
        {
            WriteFileOnly(connection, fileHeader, metrics);
            return false;
        }

        using (reader)
        {
            int localSucceeded = 0;
            int localFailed = 0;
            bool readSucceeded;
            CityGmlFile finalFile;

            // Der Reader und die Schreibtransaktion laufen gemeinsam bis zum Dateiende. Ein später
            // XML-Fehler verwirft damit alle zuvor aus dieser Datei geschriebenen Buildings.
            using (var transaction = connection.BeginTransaction())
            using (var writeContext = new WriteSqlite.SqliteWriteContext(connection, transaction))
            {
                bool fileWritten;
                int fileSqlId;
                using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                    fileWritten = WriteSqlite.WriteToSqlite(writeContext, fileHeader, out fileSqlId);
                if (!fileWritten)
                    throw new InvalidOperationException("Failed to write CityGmlFile to database.");

                Console.WriteLine($"  CityGmlFile ID: {fileSqlId}");
                string objSuffix = SanitizeFilePart(Path.GetFileNameWithoutExtension(gmlFile));
                int sourceObjIndex = 0;

                while (true)
                {
                    Building building;
                    bool hasBuilding;
                    using (metrics?.Measure(BatchPhase.ReadCityGml) ?? default)
                        hasBuilding = reader.TryReadNext(out building);
                    if (!hasBuilding) break;

                    metrics?.RecordBuilding(building);
                    ProcessBuilding(in precision, writeContext, fileSqlId, building,
                        outputFolder, objSuffix, ref sourceObjIndex, metrics, writeObj,
                        ref localSucceeded, ref localFailed);
                }

                readSucceeded = reader.Succeeded;
                finalFile = reader.Result;
                if (readSucceeded)
                {
                    using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                        WriteSqlite.CompleteCityGmlFile(writeContext, fileSqlId, finalFile);
                    using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                        transaction.Commit();
                }
            }

            if (!readSucceeded)
            {
                Console.WriteLine($"  Error: CityGML reading failed: {finalFile.Log}");
                WriteFileOnly(connection, finalFile, metrics);
                return false;
            }

            succeededParts = localSucceeded;
            failedParts = localFailed;
            return true;
        }
    }

    private static void WriteFileOnly(Microsoft.Data.Sqlite.SqliteConnection connection,
        CityGmlFile file, RunMetrics? metrics)
    {
        using var transaction = connection.BeginTransaction();
        using var writeContext = new WriteSqlite.SqliteWriteContext(connection, transaction);
        bool written;
        using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
            written = WriteSqlite.WriteToSqlite(writeContext, file, out _);
        if (!written)
            throw new InvalidOperationException($"Failed to write CityGML error record for {file.Filename}.");
        using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
            transaction.Commit();
    }

    private static void ProcessBuilding(in Precision precision,
        WriteSqlite.SqliteWriteContext writeContext, int fileSqlId, Building building,
        string outputFolder, string objSuffix, ref int sourceObjIndex, RunMetrics? metrics,
        bool writeObj, ref int succeededParts, ref int failedParts)
    {
#if DEBUG
        Console.WriteLine($"  Building: {building.GmlId}");
#endif
        var validSolids = new List<BuildingPart>();
        var invalidParts = new List<BuildingPart>();
        var failureMessages = new List<string>();

        foreach (var buildingPart in building.BuildingParts)
        {
            string partLabel = buildingPart.PartGmlId ?? "unknown";
            int partObjIndex = sourceObjIndex++;
            if (writeObj)
            {
                using (metrics?.Measure(BatchPhase.SourceObjExport) ?? default)
                    buildingPart.WriteObj(outputFolder, $"source_{objSuffix}_{partObjIndex}",
                        ensureDirectoryExists: false);
                if (metrics is not null) metrics.SourceObjFiles++;
            }
#if DEBUG
            Console.WriteLine($"    OBJ source [{partObjIndex}]: {partLabel}{(writeObj ? "" : " (--obj nicht gesetzt, uebersprungen)")}");
#endif

            if (!buildingPart.IsValid || !buildingPart.HasValidLayout())
            {
#if DEBUG
                Console.WriteLine($"    Invalid before healing: {partLabel} ({buildingPart.Quality.ToLogString()})");
#endif
                failedParts++;
                if (metrics is not null)
                {
                    metrics.FailedInputBuildingParts++;
                    metrics.RecordInputFailure(buildingPart.HasValidLayout()
                        ? "input-quality-invalid"
                        : "input-layout-invalid");
                }
                string detail = buildingPart.HasValidLayout()
                    ? buildingPart.Quality.ToLogString()
                    : "inconsistent geometry layout";
                failureMessages.Add($"BuildingPart {partLabel}: invalid before healing ({detail}).");
                invalidParts.Add(MarkInvalidTree(buildingPart, ValidationStatus.Invalid, []));
                continue;
            }

            HealingResult healingResult;
            using (metrics?.Measure(BatchPhase.Healing) ?? default)
                healingResult = CityGmlHealer.Healer.Heal(
                    in precision, buildingPart, metrics?.Healing);

            if (!healingResult.Succeeded)
            {
#if DEBUG
                Console.WriteLine($"    Healing BuildingPart: {partLabel}... ✗ {healingResult.ToLogString()}");
#endif
                failedParts++;
                if (metrics is not null)
                {
                    metrics.FailedInputBuildingParts++;
                    metrics.RecordHealingFailure(healingResult);
                }
                failureMessages.Add($"BuildingPart {partLabel}: {healingResult.ToLogString()}.");
                invalidParts.Add(MarkInvalidTree(buildingPart, ValidationStatus.Failed,
                    healingResult.Issues));
                continue;
            }

            BuildingPart[] healedParts = healingResult.BuildingParts;
            succeededParts++;
            if (metrics is not null)
            {
                metrics.HealedInputBuildingParts++;
                metrics.OutputSolids += healedParts.Length;
            }
            validSolids.AddRange(healedParts);
#if DEBUG
            Console.WriteLine(healedParts.Length > 1
                ? $"    Healing BuildingPart: {partLabel}... ✓ Success ({healedParts.Length} Solids)"
                : $"    Healing BuildingPart: {partLabel}... ✓ Success");
            if (writeObj)
            {
                using (metrics?.Measure(BatchPhase.HealedObjExport) ?? default)
                {
                    for (int solid = 0; solid < healedParts.Length; solid++)
                        healedParts[solid].WriteObj(outputFolder,
                            $"healed_{objSuffix}_{partObjIndex}_solid{solid + 1}",
                            ensureDirectoryExists: false);
                }
                if (metrics is not null) metrics.HealedObjFiles += healedParts.Length;
            }
#endif
        }

        bool buildingValid = building.IsValid
            && building.BuildingParts.Length > 0
            && invalidParts.Count == 0
            && validSolids.Count > 0;
        var databaseBuilding = buildingValid
            ? building
            : MarkBuildingInvalid(building, failureMessages);
        bool buildingWritten;
        int buildingSqlId;
        using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
            buildingWritten = WriteSqlite.WriteToSqlite(
                writeContext, fileSqlId, databaseBuilding, out buildingSqlId);
        if (!buildingWritten)
            throw new InvalidOperationException($"Failed to write Building {building.GmlId}.");

        if (buildingValid)
        {
            foreach (var part in validSolids)
            {
                bool partWritten;
                using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                    partWritten = WriteSqlite.WriteToSqlite(
                        in precision, writeContext, buildingSqlId, part);
                if (!partWritten)
                    throw new InvalidOperationException(
                        $"Failed to write valid BuildingPart {part.PartGmlId ?? "unknown"}.");
            }
        }
        else
        {
            // Gueltige Geschwister entfallen bewusst. In der Fehlerdatenbank bleiben nur die
            // vollstaendigen, rekursiv invalid markierten Analysepfade fehlgeschlagener Parts.
            foreach (var part in invalidParts)
            {
                bool partWritten;
                using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                    partWritten = WriteSqlite.WriteInvalidToSqlite(
                        in precision, writeContext, buildingSqlId, part);
                if (!partWritten)
                    throw new InvalidOperationException(
                        $"Failed to write invalid BuildingPart {part.PartGmlId ?? "unknown"}.");
            }
        }
#if DEBUG
        Console.WriteLine(buildingValid
            ? $"    Database: valid building, {validSolids.Count} valid solid(s) written"
            : $"    Database: INVALID building, {invalidParts.Count} failing part path(s) written, {validSolids.Count} valid solid(s) omitted");
#endif
    }

    private static Building MarkBuildingInvalid(Building building, List<string> failureMessages)
    {
        string detail = failureMessages.Count > 0
            ? string.Join("; ", failureMessages)
            : (building.Log.Length > 0 ? building.Log : "building is not fully composed of valid solids");
        var issue = new QualityIssue(QualityCodes.BuildingContainsInvalidParts,
            QualitySeverity.Error, QualityStage.Healing,
            new GeometryTarget(GeometryTargetKind.Building, building.GmlId),
            [new QualityParameter("detail", detail)]);
        return building with
        {
            Quality = new QualityResult(ValidationStatus.Invalid,
                [.. building.Quality.Issues, issue], building.Quality.Repairs),
        };
    }

    /// <summary>
    /// Ein fehlerhaftes BuildingPart wird fuer die Analyse vollstaendig erhalten. Jeder Datensatz
    /// unterhalb dieses Fehlerpfads ist IsValid=false; die urspruenglichen Issues bleiben an ihrer
    /// praezisen Surface-/Geometrie-/Ring-Quelle erhalten.
    /// </summary>
    private static BuildingPart MarkInvalidTree(
        BuildingPart part, ValidationStatus status, QualityIssue[] additionalIssues)
    {
        var surfaces = new Surface[part.Surfaces.Length];
        for (int surfaceIndex = 0; surfaceIndex < part.Surfaces.Length; surfaceIndex++)
        {
            var sourceSurface = part.Surfaces[surfaceIndex];
            var sourceGeometry = sourceSurface.Geometry;
            var posLists = new PosList[sourceGeometry.PosLists.Length];
            for (int posListIndex = 0; posListIndex < posLists.Length; posListIndex++)
            {
                var sourcePosList = sourceGeometry.PosLists[posListIndex];
                posLists[posListIndex] = sourcePosList with
                {
                    Quality = ForceInvalid(sourcePosList.Quality, status),
                };
            }
            surfaces[surfaceIndex] = sourceSurface with
            {
                Quality = ForceInvalid(sourceSurface.Quality, status),
                Geometry = sourceGeometry with
                {
                    Quality = ForceInvalid(sourceGeometry.Quality, status),
                    PosLists = posLists,
                },
            };
        }

        var issues = additionalIssues.Length == 0
            ? part.Quality.Issues
            : [.. part.Quality.Issues, .. additionalIssues];
        return part with
        {
            Quality = new QualityResult(status, issues, part.Quality.Repairs),
            Surfaces = surfaces,
        };
    }

    private static QualityResult ForceInvalid(QualityResult quality, ValidationStatus requested)
    {
        var status = quality.Status == ValidationStatus.Failed || requested == ValidationStatus.Failed
            ? ValidationStatus.Failed
            : ValidationStatus.Invalid;
        return quality with { Status = status };
    }

    private static string SanitizeFilePart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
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
        out string[] buildingFunctions,
        out string? metricsPath,
        out bool verifyDatabase,
        out bool writeObj)
    {
        gmlFolderPath = string.Empty;
        decimals = 3;
        pointThreshold = 0.001;
        planeThreshold = 0.001;
        buildingFunctions = [];
        metricsPath = null;
        verifyDatabase = false;
        writeObj = false;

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
            else if (arg.Equals("--metrics", StringComparison.OrdinalIgnoreCase))
            {
                metricsPath = string.Empty;
            }
            else if (arg.StartsWith("--metrics=", StringComparison.OrdinalIgnoreCase))
            {
                metricsPath = arg[10..];
            }
            else if (arg.Equals("--verify", StringComparison.OrdinalIgnoreCase))
            {
                verifyDatabase = true;
            }
            else if (arg.Equals("--obj", StringComparison.OrdinalIgnoreCase))
            {
                writeObj = true;
            }
        }

        if (metricsPath is not null)
            metricsPath = string.IsNullOrWhiteSpace(metricsPath)
                ? Path.Combine(gmlFolderPath, "CityGmlHealer.metrics.json")
                : Path.GetFullPath(metricsPath);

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
        Console.WriteLine("  --metrics[=<json-path>]     Write timing, allocation and workload metrics.");
        Console.WriteLine("  --verify                    Validate SQLite integrity and export invariants.");
        Console.WriteLine("  --obj                       Write source/healed Wavefront OBJ analysis files next to the GML input (off by default; slow for large batches).");
        Console.WriteLine();
        Console.WriteLine("Example:");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001 --functions=residential,commercial");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001");
    }
}

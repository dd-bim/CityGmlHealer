using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;
using CityGmlHealer;
using Microsoft.Data.Sqlite;

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading;

namespace CityGmlHealerApp;

internal class Program
{
    /// <summary>
    /// Einstiegspunkt: liest alle CityGML-Dateien aus einem Ordner ein, versucht jedes darin
    /// enthaltene <see cref="CityGmlElements.Elements.Building"/> als Ganzes zu heilen und schreibt
    /// das Ergebnis in eine neu angelegte SQLite-Datenbank (<c>BuildingParts.db</c> im Eingabeordner).
    /// Fehlerbehandlung ist dreistufig: pro Datei (siehe innere <c>try/catch</c> in der
    /// Dateischleife), pro Verarbeitungsphase (Datenbank, Pipeline) und als letzte Absicherung für
    /// den gesamten Lauf – so bricht eine einzelne fehlerhafte Datei nie den kompletten Lauf ab.
    /// Optional kann über <c>--functions</c> ein Funktionsfilter angegeben werden; wird er nicht
    /// übergeben, werden alle Gebäude ohne Kategorieprüfung verarbeitet.
    /// </summary>
    /// <param name="args">Kommandozeilenargumente, siehe <see cref="PrintUsage"/>.</param>
    static void Main(string[] args)
    {
        try
        {
            if (!ParseArguments(args, out AppOptions options))
            {
                PrintUsage();
                Environment.ExitCode = 2;
                return;
            }

            if (!Directory.Exists(options.GmlFolderPath))
            {
                Console.WriteLine($"Error: Directory not found: {options.GmlFolderPath}");
                Environment.ExitCode = 2;
                return;
            }

            var context = new ProcessingContext(options);

            if (options.Gml2Sqlite)
            {
                Gml2Sqlite(context);
            }

            if (options.Sqlite2Gml)
            {
                Sqlite2Gml(context);
            }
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

    private static void Gml2Sqlite(ProcessingContext context)
    {
        AppOptions options = context.Options;
        Precision precision = context.Precision;
        string dbPath = context.DatabasePath;
        string temporaryDbPath = dbPath + ".tmp";

        int sucess = 0;
        int failed = 0;
        int successBuildings = 0;
        int failedBuildings = 0;
        int filesFailed = 0;

        // Analyse-OBJs gehoeren zum jeweiligen GML-Ordner. Vorlauf-Dateien werden geloescht, damit
        // der Ordner danach ausschliesslich Dateien des aktuellen Laufs enthaelt.
        using (context.Metrics?.Measure(BatchPhase.Cleanup) ?? default)
        {
            foreach (var file in Directory.EnumerateFiles(options.GmlFolderPath, "*.obj"))
                File.Delete(file);
#if DEBUG
            string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.obj"))
                File.Delete(file);
            foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.svg"))
                File.Delete(file);
#endif
        }

        // Datenbank neu erstellen
        if (File.Exists(dbPath))
            File.Delete(dbPath);

        if (File.Exists(temporaryDbPath))
            File.Delete(temporaryDbPath);

        Microsoft.Data.Sqlite.SqliteConnection connection;
        bool databaseCreated;

        using (context.Metrics?.Measure(BatchPhase.DatabaseSetup) ?? default)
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
#if DEBUG
        const string buildConfiguration = "Debug";
#else
        const string buildConfiguration = "Release";
#endif
        
        WriteSqlite.WriteValidationMetadata(
            connection,
            in precision,
            options.BuildingFunctions,
            options.GmlFolderPath,
            toolName: "CityGmlHealer",
            toolVersion: typeof(Program).Assembly
                .GetName()
                .Version?
                .ToString() ?? "unknown",
            configuration: buildConfiguration);

        string[] gmlFiles =
            Directory.GetFiles(options.GmlFolderPath, "*.gml");

        if (gmlFiles.Length == 0)
        {
            Console.WriteLine($"No GML files found in: {options.GmlFolderPath}");
            Environment.ExitCode = 1;
            return;
        }
        Console.WriteLine($"Found {gmlFiles.Length} GML file(s).");

        using (connection)
        {
            foreach (string gmlFile in gmlFiles)
            {
                context.Metrics?.RecordFile(new FileInfo(gmlFile).Length);
                Console.WriteLine();
                Console.WriteLine($"Processing: {Path.GetFileName(gmlFile)}");

                // Pro Datei abgesichert: eine einzelne fehlerhafte GML-Datei (Parse-Fehler,
                // unerwarteter Sonderfall in Healing/DB-Schreiben) darf bei vielen Dateien im
                // selben Lauf nicht den kompletten restlichen Batch mit abbrechen.
                try
                {
                    bool fileSucceeded = ProcessFile(in precision, connection, gmlFile,
                        options.GmlFolderPath, options.BuildingFunctions, context.Metrics, options.WriteObj,
                        out int fileSucceededParts, out int fileFailedParts,
                        out int fileSucceededBuildings, out int fileFailedBuildings,
                        options.MaxParallelism);
                    if (fileSucceeded)
                    {
                        sucess += fileSucceededParts;
                        failed += fileFailedParts;
                        successBuildings += fileSucceededBuildings;
                        failedBuildings += fileFailedBuildings;
                    }
                    else
                    {
                        filesFailed++;
                        if (context.Metrics is not null) context.Metrics.FailedGmlFiles++;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  Error: Failed to process file {Path.GetFileName(gmlFile)}: {ex.Message}");
                    filesFailed++;
                    if (context.Metrics is not null) context.Metrics.FailedGmlFiles++;
                }
            }

            using (context.Metrics?.Measure(BatchPhase.DatabaseFinalize) ?? default)
                WriteSqlite.CompleteDatabase(connection);
        }

        using (context.Metrics?.Measure(BatchPhase.DatabaseSetup) ?? default)
            File.Move(temporaryDbPath, dbPath, overwrite: true);

        Console.WriteLine();
        Console.WriteLine("Processing completed successfully.");
        Console.WriteLine($"Database created at: {dbPath}");
        Console.WriteLine($"  Total Buildings healed successfully: {successBuildings}");
        Console.WriteLine($"  Total Buildings failed to heal: {failedBuildings}");
        if (successBuildings + failedBuildings > 0)
        {
            Console.WriteLine($"  Relative Buildings failed: {failedBuildings * 100.0 / (successBuildings + failedBuildings):F2}%");
        }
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
        if (context.Metrics is not null && options.MetricsPath is not null)
        {
#if DEBUG
            const string configuration = "Debug";
#else
            const string configuration = "Release";
#endif
            context.Metrics.Write(options.MetricsPath,
                new BenchmarkSettings(options.GmlFolderPath, configuration, options.Decimals,
                    options.PointThreshold, options.PlaneThreshold, options.BuildingFunctions), dbPath);
            Console.WriteLine($"  Metrics written to: {options.MetricsPath}");
        }
        if (options.VerifyDatabase)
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

    private static void Sqlite2Gml(ProcessingContext context)
    {
        AppOptions options = context.Options;
        Precision precision = context.Precision;

        if (!File.Exists(context.DatabasePath))
        {
            Console.WriteLine(
                $"Error: Database not found: {context.DatabasePath}");

            Environment.ExitCode = 1;
            return;
        }

        string[] gmlFiles =
            Directory.GetFiles(options.GmlFolderPath, "*.gml");

        using var connection = new SqliteConnection(
            $"Data Source={context.DatabasePath}");

        connection.Open();

        var geometryProvider = new SqliteGeometryProvider(
            connection,
            in precision);

        int buildingsReplaced = 0;
        int buildingsSkipped = 0;
        int buildingsUnchanged = 0;
        foreach (string gmlFile in gmlFiles)
        {
            string outputFilePath = Path.Combine(
                    options.GmlFolderPath,
                    $"{Path.GetFileNameWithoutExtension(gmlFile)}_healed.gml");



            bool success = ReplaceCityGml.TryProcess(
                in precision,
                gmlFile,
                outputFilePath,
                options.BuildingFunctions,
                findReplacement: building =>
                {
                    if (!geometryProvider.TryLoadReplacement(
                            building,
                            out Building replacement))
                    {
                        buildingsUnchanged++;
                        return null;
                    }
                    if (!options.ReplaceWithInvalids && !replacement.IsValid)
                    {
                      buildingsSkipped++;
                      return null;
                    }

                    buildingsReplaced++;
                    return replacement;
                },
                out ReplaceCityGmlResult result);
            Console.WriteLine();
            Console.WriteLine("GML Replacement completed successfully.");
            Console.WriteLine("--- Results ---");
            Console.WriteLine($"Buildings read: {result.BuildingsRead}");
            Console.WriteLine($"Buildings replaced: {result.BuildingsReplaced}");
            Console.WriteLine($"Buildings unchanged: {buildingsUnchanged}");
            Console.WriteLine($"Buildings kept (invalid): {buildingsSkipped}");
            Console.WriteLine($"Output: {outputFilePath}");
        }
    }

    internal static bool ProcessFile(in Precision precision,
        Microsoft.Data.Sqlite.SqliteConnection connection, string gmlFile, string outputFolder,
        string[] buildingFunctions, RunMetrics? metrics, bool writeObj,
        out int succeededParts, out int failedParts,
        out int succeededBuildings, out int failedBuildings,
        int maxParallelism = 1)
    {
        succeededParts = 0;
        failedParts = 0;
        succeededBuildings = 0;
        failedBuildings = 0;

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
            int localSucceededBuildings = 0;
            int localFailedBuildings = 0;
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

                var localPrecision = precision;   // in-Parameter darf nicht in eine Lambda einfliessen
                RunHealingPipeline(in precision, reader, metrics, maxParallelism,
                    (building, healingResult) =>
                        WriteBuildingResult(in localPrecision, writeContext, fileSqlId, building,
                            healingResult, outputFolder, objSuffix, ref sourceObjIndex,
                            metrics, writeObj, ref localSucceeded, ref localFailed,
                            ref localSucceededBuildings, ref localFailedBuildings));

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
            succeededBuildings = localSucceededBuildings;
            failedBuildings = localFailedBuildings;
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

    /// <summary>
    /// Pipelinetiefe je Heiler-Thread: so viele Gebäude dürfen pro Thread gleichzeitig unterwegs sein
    /// (gelesen, aber noch nicht geschrieben). Groß genug, dass ein einzelnes teures Gebäude die
    /// übrigen Threads nicht leerlaufen lässt, klein genug, dass der Speicherbedarf beschränkt bleibt.
    /// </summary>
    private const int PipelineDepthPerWorker = 4;

    /// <summary>
    /// Ein Gebäude auf seinem Weg durch die Pipeline. <see cref="Completed"/> trennt Heilen und
    /// Schreiben: der Schreiber nimmt die Aufträge in Eingabereihenfolge entgegen und wartet je
    /// Auftrag darauf, dass irgendein Heiler-Thread ihn fertiggestellt hat. Set/Wait stellt zugleich
    /// die Sichtbarkeit von <see cref="Result"/> und <see cref="Error"/> für den Schreiber sicher.
    /// </summary>
    private sealed class HealJob
    {
        public required Building Building { get; init; }
        public HealingResult? Result;
        public Exception? Error;
        // spinCount 0: der Schreiber wartet regelmaessig einige Millisekunden auf einen Heiler. Das
        // voreingestellte Spinnen wuerde dabei einen vollen Kern verbrennen, der den Heilern fehlt --
        // messbar als deutlich hoehere CPU-Zeit bei unveraenderter Arbeit.
        public readonly ManualResetEventSlim Completed = new(initialState: false, spinCount: 0);
    }

    /// <summary>
    /// Führt Lesen, Heilen und Schreiben als überlappende Pipeline aus: der streamende XML-Reader,
    /// <paramref name="maxParallelism"/> Heiler-Threads und der Schreiber laufen GLEICHZEITIG. Lesen
    /// und Schreiben sind je für sich nicht parallelisierbar und machen zusammen über die Hälfte der
    /// Arbeit aus; ohne die Überlappung stünden während dieser Zeit alle Kerne still.
    ///
    /// Lesen und Schreiben bleiben je für sich streng sequenziell (ein vorwärtsstreamender Reader
    /// bzw. EINE SQLite-Transaktion), und <paramref name="writeResult"/> wird ausschließlich auf dem
    /// AUFRUFENDEN Thread und strikt in Eingabereihenfolge aufgerufen. Datenbank-Ids, Konsolenausgabe
    /// und OBJ-Nummerierung sind deshalb bitgleich zum sequenziellen Lauf -- die Parallelisierung ist
    /// von außen nicht beobachtbar.
    ///
    /// Eine Heileinheit ist das GESAMTE Building in EINEM
    /// <see cref="CityGmlHealer.Healer.Heal"/>-Aufruf, nicht jedes seiner BuildingParts einzeln: es
    /// gelingt oder scheitert als Ganzes, passend zur Ausgabesemantik (ein Building ist in SQLite nur
    /// valide, wenn ALLE seine Teile valide Solids ergeben). Der Quell-OBJ-Export bleibt unabhängig
    /// davon pro EINGABE-Teil.
    ///
    /// Das parallele Heilen ist zulässig, weil <see cref="CityGmlHealer.Healer.Heal"/> ausschließlich
    /// auf seinem eigenen, je Aufruf neu erzeugten <c>SolidMesh</c> arbeitet und im Healer kein
    /// statischer veränderlicher Zustand existiert (die DEBUG-Zähler in <c>HealerDiagnostics</c>
    /// zählen atomar). Jeder Heiler misst in ein EIGENES <see cref="CityGmlHealer.HealingMetrics"/>
    /// und meldet es am Ende serialisiert zurück, da dessen Addition nicht atomar ist.
    ///
    /// <paramref name="maxParallelism"/> = 1 nimmt bewusst den durchgehend sequenziellen Weg ohne
    /// jede Nebenläufigkeit -- der Vergleichsmaßstab für Determinismusprüfungen und das Debuggen
    /// einer einzelnen Heilung.
    /// </summary>
    private static void RunHealingPipeline(
        in Precision precision, ReadCityGml.BuildingReader reader, RunMetrics? metrics,
        int maxParallelism, Action<Building, HealingResult> writeResult)
    {
        var localPrecision = precision;   // in-Parameter darf nicht in eine Lambda einfliessen
        var sharedHealingMetrics = metrics?.Healing;

        if (maxParallelism <= 1)
        {
            while (true)
            {
                Building building;
                bool hasBuilding;
                using (metrics?.Measure(BatchPhase.ReadCityGml) ?? default)
                    hasBuilding = reader.TryReadNext(out building);
                if (!hasBuilding) return;
                metrics?.RecordBuilding(building);

                HealingResult result;
                using (metrics?.Measure(BatchPhase.Healing) ?? default)
                    result = CityGmlHealer.Healer.Heal(in localPrecision, building, sharedHealingMetrics);
                writeResult(building, result);
            }
        }

        int depth = maxParallelism * PipelineDepthPerWorker;
        using var pending = new BlockingCollection<HealJob>(depth);   // Leser -> Heiler
        using var ordered = new BlockingCollection<HealJob>(depth);   // Leser -> Schreiber
        using var cancellation = new CancellationTokenSource();
        object mergeLock = new();
        Exception? readerError = null;

        var readerThread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    Building building;
                    bool hasBuilding;
                    using (metrics?.Measure(BatchPhase.ReadCityGml) ?? default)
                        hasBuilding = reader.TryReadNext(out building);
                    if (!hasBuilding) return;
                    metrics?.RecordBuilding(building);

                    var job = new HealJob { Building = building };
                    // Erst in die Schreib-, dann in die Heilwarteschlange: der Schreiber kennt einen
                    // Auftrag damit nie spaeter als die Heiler. Beide sind beschraenkt und bremsen
                    // den Leser, sobald Heilen oder Schreiben nicht nachkommt.
                    ordered.Add(job, cancellation.Token);
                    pending.Add(job, cancellation.Token);
                }
            }
            catch (OperationCanceledException) { /* Schreiber ist ausgestiegen, siehe finally dort. */ }
            catch (Exception ex) { readerError = ex; }
            finally
            {
                ordered.CompleteAdding();
                pending.CompleteAdding();
            }
        })
        { IsBackground = true, Name = "citygml-read" };

        var healerThreads = new Thread[maxParallelism];
        for (int index = 0; index < healerThreads.Length; index++)
        {
            healerThreads[index] = new Thread(() =>
            {
                var workerMetrics = sharedHealingMetrics is null
                    ? null : new CityGmlHealer.HealingMetrics();
                try
                {
                    foreach (var job in pending.GetConsumingEnumerable(cancellation.Token))
                    {
                        // Ein gescheiterter Heilversuch darf den Auftrag niemals unsignalisiert
                        // lassen -- der Schreiber wartet auf genau dieses Ereignis.
                        try
                        {
                            using (metrics?.Measure(BatchPhase.Healing) ?? default)
                                job.Result = CityGmlHealer.Healer.Heal(
                                    in localPrecision, job.Building, workerMetrics);
                        }
                        catch (Exception ex) { job.Error = ex; }
                        finally { job.Completed.Set(); }
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    if (workerMetrics is not null && sharedHealingMetrics is not null)
                        lock (mergeLock) sharedHealingMetrics.AddFrom(workerMetrics);
                }
            })
            { IsBackground = true, Name = $"citygml-heal-{index}" };
        }

        readerThread.Start();
        foreach (var healerThread in healerThreads) healerThread.Start();

        try
        {
            foreach (var job in ordered.GetConsumingEnumerable())
            {
                job.Completed.Wait();
                if (job.Error is not null)
                    throw new InvalidOperationException(
                        $"Healing building {job.Building.GmlId} threw.", job.Error);
                writeResult(job.Building, job.Result!);
                job.Completed.Dispose();
            }
        }
        finally
        {
            // Auf dem Fehlerpfad haengen Leser und Heiler sonst dauerhaft in Add/Take fest. Auf dem
            // Erfolgspfad ist das Abbrechen wirkungslos: eine leergelaufene, abgeschlossene
            // Warteschlange beendet ihre Konsumenten bereits von selbst.
            cancellation.Cancel();
            readerThread.Join();
            foreach (var healerThread in healerThreads) healerThread.Join();
        }

        if (readerError is not null)
            throw readerError;
    }

    /// <summary>
    /// Schreibt das Ergebnis EINES Gebäudes (OBJ-Analysedateien, Datenbank, Zähler). Läuft immer
    /// sequenziell in Eingabereihenfolge -- SQLite-Transaktion, <paramref name="sourceObjIndex"/> und
    /// die Konsolenausgabe sind gemeinsamer Zustand.
    /// </summary>
    private static void WriteBuildingResult(in Precision precision,
        WriteSqlite.SqliteWriteContext writeContext, int fileSqlId, Building building,
        HealingResult healingResult,
        string outputFolder, string objSuffix, ref int sourceObjIndex, RunMetrics? metrics,
        bool writeObj, ref int succeededParts, ref int failedParts,
        ref int succeededBuildings, ref int failedBuildings)
    {
#if DEBUG
        Console.WriteLine($"  Building: {building.GmlId}");
#endif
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
            //Console.WriteLine($"    OBJ source [{partObjIndex}]: {partLabel}{(writeObj ? "" : " (--obj nicht gesetzt, uebersprungen)")}");
#endif
        }

        if (!healingResult.Succeeded)
        {
#if DEBUG
            Console.WriteLine($"    Healing Building: {building.GmlId}... ✗ {healingResult.ToLogString()}");
#endif
            failedParts += building.BuildingParts.Length;
            failedBuildings++;
            if (metrics is not null)
            {
                metrics.FailedInputBuildingParts += building.BuildingParts.Length;
                metrics.FailedBuildings++;
                metrics.RecordHealingFailure(healingResult);
            }
            var invalidStatus = healingResult.Status == HealingStatus.InvalidInput
                ? ValidationStatus.Invalid
                : ValidationStatus.Failed;
            var invalidParts = building.BuildingParts
                .Select(part => MarkInvalidTree(part, invalidStatus, healingResult.Issues))
                .ToArray();
            var invalidBuilding = MarkBuildingInvalid(building,
                [$"Building {building.GmlId}: {healingResult.ToLogString()}."]);

            bool invalidBuildingWritten;
            int invalidBuildingSqlId;
            using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                invalidBuildingWritten = WriteSqlite.WriteToSqlite(
                    writeContext, fileSqlId, invalidBuilding, out invalidBuildingSqlId);
            if (!invalidBuildingWritten)
                throw new InvalidOperationException($"Failed to write Building {building.GmlId}.");
            foreach (var part in invalidParts)
            {
                bool partWritten;
                using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                    partWritten = WriteSqlite.WriteInvalidToSqlite(
                        in precision, writeContext, invalidBuildingSqlId, part);
                if (!partWritten)
                    throw new InvalidOperationException(
                        $"Failed to write invalid BuildingPart {part.PartGmlId ?? "unknown"}.");
            }
#if DEBUG
            Console.WriteLine($"    Database: INVALID building, {invalidParts.Length} failing part path(s) written");
#endif
            return;
        }

        var healedParts = healingResult.BuildingParts;
        succeededParts += building.BuildingParts.Length;
        succeededBuildings++;
        if (metrics is not null)
        {
            metrics.HealedInputBuildingParts += building.BuildingParts.Length;
            metrics.HealedBuildings++;
            metrics.OutputSolids += healedParts.Length;
        }
#if DEBUG
        if (healingResult.Log is { } log) HealerDiagnostics.RecordSuccess(healedParts.Length, log);
        Console.WriteLine(healedParts.Length != building.BuildingParts.Length
            ? $"    Healing Building: {building.GmlId}... ✓ Success ({healedParts.Length} Solid(s))"
            : $"    Healing Building: {building.GmlId}... ✓ Success");
#endif
        // Laeuft wie der Quell-OBJ-Export oben in JEDER Konfiguration: --obj ist opt-in und im
        // Normallauf aus, kostet also nichts; waere der geheilte Export dagegen DEBUG-gated, lieferte
        // ein Release-Lauf mit --obj kommentarlos nur die halbe Ausgabe (Quelle ohne Ergebnis).
        if (writeObj)
        {
            using (metrics?.Measure(BatchPhase.HealedObjExport) ?? default)
            {
                for (int solid = 0; solid < healedParts.Length; solid++)
                    healedParts[solid].WriteObj(outputFolder,
                        $"healed_{objSuffix}_{solid + 1}", ensureDirectoryExists: false);
            }
            if (metrics is not null) metrics.HealedObjFiles += healedParts.Length;
        }

        // Building-weit aggregierte Heilungsdokumentation (Quality ADE Stufe B) an die Building-
        // Quality haengen, bevor der Datensatz geschrieben wird (Dedup-Luecken, Boundary-Alignment,
        // Lochschluss, Kantenvereinfachung, Koordinatenkorrektur -- je als EINE RepairAction).
        var buildingToWrite = healingResult.BuildingRepairs.Length == 0
            ? building
            : building with
            {
                Quality = new QualityResult(building.Quality.Status, building.Quality.Issues,
                    [.. building.Quality.Repairs, .. healingResult.BuildingRepairs]),
            };

        bool buildingWritten;
        int buildingSqlId;
        using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
            buildingWritten = WriteSqlite.WriteToSqlite(
                writeContext, fileSqlId, buildingToWrite, out buildingSqlId);
        if (!buildingWritten)
            throw new InvalidOperationException($"Failed to write Building {building.GmlId}.");

        foreach (var part in healedParts)
        {
            bool partWritten;
            using (metrics?.Measure(BatchPhase.SqliteWrite) ?? default)
                partWritten = WriteSqlite.WriteToSqlite(
                    in precision, writeContext, buildingSqlId, part);
            if (!partWritten)
                throw new InvalidOperationException(
                    $"Failed to write valid BuildingPart {part.PartGmlId ?? "unknown"}.");
        }
#if DEBUG
        Console.WriteLine($"    Database: valid building, {healedParts.Length} valid solid(s) written");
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
        foreach(var (sourceSurface, surfaceIndex, sourceGeometry, _) in SurfaceExtensions.EnumerateSurfacesIdxAndGeometriesIdx(part.Surfaces))
        { 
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
                    Geometries = new List<SurfaceGeometry> { sourceGeometry with
                    {
                        Quality = ForceInvalid(sourceGeometry.Quality, status),
                        PosLists = posLists,
                    } },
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
        out AppOptions options)
    {
        var defaultOptions = new AppOptions(
               GmlFolderPath: string.Empty,
               Decimals: 3,
               PointThreshold: 0.001,
               PlaneThreshold: 0.001,
               BuildingFunctions: [],
               MetricsPath: null,
               VerifyDatabase: false,
               WriteObj: false,
               MaxParallelism: Math.Max(1, Environment.ProcessorCount - 2),
               Sqlite2Gml: false,
               Gml2Sqlite: false,
               ReplaceWithInvalids: false);

        if (args.Length < 1)
        {
            options = defaultOptions;
            return false;
        }

        string gmlFolderPath = args[0];
        int decimals = 3;
        double pointThreshold = 0.001;
        double planeThreshold = 0.001;
        string[] buildingFunctions = [];
        string? metricsPath = null;
        bool verifyDatabase = false;
        bool writeObj = false;
        int maxParallelism = Math.Max(1, Environment.ProcessorCount - 2);
        bool sqlite2gml = false;
        bool gml2sqlite = false;
        bool replaceWithInvalids = false;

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
            else if (arg.StartsWith("--max-parallelism=", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(arg.AsSpan(18), out maxParallelism) || maxParallelism < 1)
                    maxParallelism = Math.Max(1, Environment.ProcessorCount - 2);
            }
            else if (arg.Equals("--sqlite2gml", StringComparison.OrdinalIgnoreCase))
            {
                sqlite2gml = true;
            }
            else if (arg.Equals("--gml2sqlite", StringComparison.OrdinalIgnoreCase))
            {
                gml2sqlite = true;
            }
            else if (arg.Equals("--replace-with-invalids", StringComparison.OrdinalIgnoreCase))
            {
                replaceWithInvalids = true;
            }
            else if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase))
            {
                options = defaultOptions;
                return false;
            }
        }
        if (!sqlite2gml && !gml2sqlite) // default: both directions if neither is specified
        {
            sqlite2gml = true;
            gml2sqlite = true;
        }

        if (metricsPath is not null)
            metricsPath = string.IsNullOrWhiteSpace(metricsPath)
                ? Path.Combine(gmlFolderPath, "CityGmlHealer.metrics.json")
                : Path.GetFullPath(metricsPath);

        options = new AppOptions(
            GmlFolderPath: gmlFolderPath,
            Decimals: decimals,
            PointThreshold: pointThreshold,
            PlaneThreshold: planeThreshold,
            BuildingFunctions: buildingFunctions,
            MetricsPath: metricsPath,
            VerifyDatabase: verifyDatabase,
            WriteObj: writeObj,
            MaxParallelism: maxParallelism,
            Sqlite2Gml: sqlite2gml,
            Gml2Sqlite: gml2sqlite,
            ReplaceWithInvalids: replaceWithInvalids);

        return !string.IsNullOrEmpty(gmlFolderPath);
    }

    /// <summary>
    /// Gibt die Kommandozeilen-Hilfe aus (wenn <see cref="ParseArguments"/> keinen Eingabeordner findet).
    /// </summary>
    private static void PrintUsage()
    {
        Console.WriteLine("Usage: CityGmlHealerApp <gml-folder-path> [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --decimals=<n>              Decimal places for precision (default: 3)");
        Console.WriteLine("  --point-threshold=<n>       Point threshold (default: 0.001)");
        Console.WriteLine("  --plane-threshold=<n>       Plane threshold (default: 0.001)");
        Console.WriteLine("  --functions=<func1,func2>   Optional building function filter (comma-separated). If omitted, all buildings are processed.");
        Console.WriteLine("  --metrics[=<json-path>]     Write timing, allocation and workload metrics.");
        Console.WriteLine("  --verify                    Validate SQLite integrity and export invariants.");
        Console.WriteLine("  --obj                       Write source/healed Wavefront OBJ analysis files next to the GML input (off by default; slow for large batches).");
        Console.WriteLine("  --max-parallelism=<n>       Healing threads, alongside one reader and one writer thread (default: CPU count - 2; 1 = fully sequential).");
        Console.WriteLine("  --gml2sqlite                Convert CityGML folder to SQLite database.");
        Console.WriteLine("  --sqlite2gml                Convert SQLite database back to CityGML.");
        Console.WriteLine("  --replace-with-invalids     Replace previous invalid buildings with still invalid geometry from Healer (default: false).");
        Console.WriteLine("  --help                      Show this help message.");
        Console.WriteLine();
        Console.WriteLine("Example:");
        Console.WriteLine("  CityGmlHealerApp C:\\gml-data --decimals=3 --point-threshold=0.001 --functions=residential,commercial");
        Console.WriteLine("  CityGmlHealerApp C:\\gml-data --decimals=3 --point-threshold=0.001");
    }

    private sealed record AppOptions(
        string GmlFolderPath,
        int Decimals,
        double PointThreshold,
        double PlaneThreshold,
        string[] BuildingFunctions,
        string? MetricsPath,
        bool VerifyDatabase,
        bool WriteObj,
        int MaxParallelism,
        bool Gml2Sqlite,
        bool Sqlite2Gml,
        bool ReplaceWithInvalids);

    private sealed class ProcessingContext
    {
        public ProcessingContext(AppOptions options)
        {
            Options = options;
            Precision = new Precision(
                options.Decimals,
                options.PointThreshold,
                options.PlaneThreshold);

            Metrics = options.MetricsPath is null
                ? null
                : new RunMetrics();

            DatabasePath = Path.Combine(
                options.GmlFolderPath,
                "BuildingParts.db");
        }

        public AppOptions Options { get; }

        public Precision Precision { get; }

        public RunMetrics? Metrics { get; }

        public string DatabasePath { get; }
    }
}

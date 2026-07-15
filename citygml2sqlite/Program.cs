using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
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

            // Analyse-OBJs gehoeren zum jeweiligen GML-Batch und werden in beiden Build-Versionen
            // erzeugt. Der Ordner enthaelt danach ausschliesslich Dateien des aktuellen Laufs.
            foreach (var file in Directory.EnumerateFiles(gmlFolderPath, "*.obj"))
                File.Delete(file);
#if DEBUG
            string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.obj"))
                File.Delete(file);
            foreach (var file in Directory.EnumerateFiles(processDirectory ?? string.Empty, "*.svg"))
                File.Delete(file);
#endif
            int sucess = 0;
            int failed = 0;
            int filesFailed = 0;

            var precision = new Precision(decimals, pointThreshold, planeThreshold);
            var dbPath = Path.Combine(gmlFolderPath, "BuildingParts.db");
            var temporaryDbPath = dbPath + ".tmp";

            // Eine vorhandene Ergebnis- oder Temporaerdatenbank wird immer verworfen; dieser Lauf
            // darf niemals unbemerkt Daten eines frueheren Laufs weitertragen.
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(temporaryDbPath)) File.Delete(temporaryDbPath);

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

                            string objSuffix = SanitizeFilePart(Path.GetFileNameWithoutExtension(gmlFile));
                            int sourceObjIndex = 0;
                            foreach (var building in cityGmlFile.Buildings)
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
                                    buildingPart.WriteObj(
                                        gmlFolderPath, $"source_{objSuffix}_{partObjIndex}");
#if DEBUG
                                    Console.WriteLine($"    OBJ source [{partObjIndex}]: {partLabel}");
#endif

                                    if (!buildingPart.IsValid || !buildingPart.HasValidLayout())
                                    {
#if DEBUG
                                        Console.WriteLine($"    Invalid before healing: {partLabel} ({buildingPart.Quality.ToLogString()})");
#endif
                                        failed++;
                                        string detail = buildingPart.HasValidLayout()
                                            ? buildingPart.Quality.ToLogString()
                                            : "inconsistent geometry layout";
                                        failureMessages.Add($"BuildingPart {partLabel}: invalid before healing ({detail}).");
                                        invalidParts.Add(MarkInvalidTree(buildingPart, ValidationStatus.Invalid, null));
                                        continue;
                                    }

                                    bool healed = CityGmlHealer.Healer.TryHeal(
                                        in precision, buildingPart, out BuildingPart[] healedParts);

                                    if (!healed || healedParts.Length == 0
                                        || healedParts.Any(static part => !part.IsValid || !part.HasValidLayout()))
                                    {
#if DEBUG
                                        Console.WriteLine($"    Healing BuildingPart: {partLabel}... ✗ Failed");
#endif
                                        failed++;
                                        failureMessages.Add($"BuildingPart {partLabel}: healing failed.");
                                        var issue = new QualityIssue(QualityCodes.HealingFailed,
                                            QualitySeverity.Error, QualityStage.Healing,
                                            new GeometryTarget(GeometryTargetKind.BuildingPart, partLabel), []);
                                        invalidParts.Add(MarkInvalidTree(
                                            buildingPart, ValidationStatus.Failed, issue));
                                        continue;
                                    }

                                    sucess++;
                                    validSolids.AddRange(healedParts);
#if DEBUG
                                    Console.WriteLine(healedParts.Length > 1
                                        ? $"    Healing BuildingPart: {partLabel}... ✓ Success ({healedParts.Length} Solids)"
                                        : $"    Healing BuildingPart: {partLabel}... ✓ Success");
                                    for (int solid = 0; solid < healedParts.Length; solid++)
                                        healedParts[solid].WriteObj(gmlFolderPath,
                                            $"healed_{objSuffix}_{partObjIndex}_solid{solid + 1}");
#endif
                                }

                                bool buildingValid = building.IsValid
                                    && building.BuildingParts.Length > 0
                                    && invalidParts.Count == 0
                                    && validSolids.Count > 0;
                                var databaseBuilding = buildingValid
                                    ? building
                                    : MarkBuildingInvalid(building, failureMessages);
                                if (!WriteSqlite.WriteToSqlite(
                                    writeContext, cityGmlFileSqlId, databaseBuilding, out var buildingSqlId))
                                {
                                    Console.WriteLine($"    Warning: Failed to write Building to database.");
                                    continue;
                                }

                                if (buildingValid)
                                {
                                    foreach (var part in validSolids)
                                    {
                                        if (!WriteSqlite.WriteToSqlite(
                                            in precision, writeContext, buildingSqlId, part))
                                            throw new InvalidOperationException(
                                                $"Failed to write valid BuildingPart {part.PartGmlId ?? "unknown"}.");
                                    }
                                }
                                else
                                {
                                    // Gueltige Geschwister entfallen bewusst. In der Fehlerdatenbank
                                    // bleiben nur die vollstaendigen, rekursiv invalid markierten
                                    // Analysepfade der fehlgeschlagenen BuildingParts.
                                    foreach (var part in invalidParts)
                                    {
                                        if (!WriteSqlite.WriteInvalidToSqlite(
                                            in precision, writeContext, buildingSqlId, part))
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

                            transaction.Commit();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"  Error: Failed to process file {Path.GetFileName(gmlFile)}: {ex.Message}");
                            filesFailed++;
                        }
                    }
                }

                // Die alte Datenbank wurde zu Beginn bewusst entfernt. Nur eine vollstaendig
                // geschlossene temporaere Datenbank wird zum sichtbaren Endergebnis.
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
    /// praezisen Surface-/Polygon-/Ring-Quelle erhalten.
    /// </summary>
    private static BuildingPart MarkInvalidTree(
        BuildingPart part, ValidationStatus status, QualityIssue? additionalIssue)
    {
        var surfaces = new Surface[part.Surfaces.Length];
        for (int surfaceIndex = 0; surfaceIndex < part.Surfaces.Length; surfaceIndex++)
        {
            var sourceSurface = part.Surfaces[surfaceIndex];
            var polygons = new Polygon[sourceSurface.Polygons.Length];
            for (int polygonIndex = 0; polygonIndex < sourceSurface.Polygons.Length; polygonIndex++)
            {
                var sourcePolygon = sourceSurface.Polygons[polygonIndex];
                var rings = new LinearRing[sourcePolygon.LinearRings.Length];
                for (int ringIndex = 0; ringIndex < rings.Length; ringIndex++)
                {
                    var sourceRing = sourcePolygon.LinearRings[ringIndex];
                    rings[ringIndex] = sourceRing with
                    {
                        Quality = ForceInvalid(sourceRing.Quality, status),
                    };
                }
                polygons[polygonIndex] = sourcePolygon with
                {
                    Quality = ForceInvalid(sourcePolygon.Quality, status),
                    LinearRings = rings,
                };
            }
            surfaces[surfaceIndex] = sourceSurface with
            {
                Quality = ForceInvalid(sourceSurface.Quality, status),
                Polygons = polygons,
            };
        }

        var issues = additionalIssue is null
            ? part.Quality.Issues
            : [.. part.Quality.Issues, additionalIssue];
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

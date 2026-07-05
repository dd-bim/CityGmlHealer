using CityGmlElements;
using CityGmlGeometry;
using CityGMLBuildingPartHealer;

using System;
using System.Globalization;
using System.IO;

namespace citygml2sqlite;

internal class Program
{
    /// <summary>
    /// Entry point that reads CityGML files, heals valid building parts, and writes the results to SQLite.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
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

            var precision = new Precision(decimals, pointThreshold, planeThreshold);
            var dbPath = Path.Combine(gmlFolderPath, "BuildingParts.db");

            if (!WriteSqlite.WriteToSqlite(dbPath, out var connection))
            {
                Console.WriteLine("Error: Failed to create SQLite database.");
                return;
            }

            Console.WriteLine($"Database created at: {dbPath}");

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

                        var cityGmlFile = ReadCityGml.ReadCityGmlFile(precision, gmlFile, buildingFunctions);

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
                            Console.WriteLine($"  Building: {building.GmlId}");

                            if (!WriteSqlite.WriteToSqlite(writeContext, cityGmlFileSqlId, building, out var buildingSqlId))
                            {
                                Console.WriteLine($"    Warning: Failed to write Building to database.");
                                continue;
                            }

                            foreach (var buildingPart in building.BuildingParts)
                            {
                                var partToWrite = buildingPart;
                                if (buildingPart.BuildingPartErrors == CityGmlElements.Errors.BuildingPartError.None)
                                {
#if false
                                    buildingPart.WriteObj(null, "original");
#endif
                                    Console.Write($"    Healing BuildingPart: {buildingPart.PartGmlId ?? "unknown"}...");

                                    if (BuildingPartSolid.TryHeal(precision, cityGmlFileSqlId, buildingSqlId, buildingPart, out partToWrite))
                                    {
                                        Console.WriteLine(" ✓ Success");
                                        sucess++;
                                    }
                                    else
                                    {
                                        Console.WriteLine(" ✗ Failed");
                                        failed++;
                                    }
                                }
                                else
                                {
                                    Console.WriteLine($"    Writing invalid BuildingPart: {buildingPart.PartGmlId ?? "unknown"}");
                                }

                                if (!WriteSqlite.WriteToSqlite(writeContext, buildingSqlId, partToWrite))
                                {
                                    Console.WriteLine($"      Error: Failed to write BuildingPart to database.");
                                }
                            }
                        }

                        transaction.Commit();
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
    /// Prints the command line usage summary.
    /// </summary>
    private static void PrintUsage()
    {
        Console.WriteLine("Usage: citygml2sqlite <gml-folder-path> [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --decimals=<n>              Decimal places for precision (default: 3)");
        Console.WriteLine("  --point-threshold=<n>       Point threshold (default: 0.001)");
        Console.WriteLine("  --plane-threshold=<n>       Plane threshold (default: 0.001)");
        Console.WriteLine("  --functions=<func1,func2>   Building function categories (comma-separated)");
        Console.WriteLine();
        Console.WriteLine("Example:");
        Console.WriteLine("  citygml2sqlite C:\\gml-data --decimals=3 --point-threshold=0.001 --functions=residential,commercial");
    }
}

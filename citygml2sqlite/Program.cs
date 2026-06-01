using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGMLBuildingPartHealer;

using Microsoft.Data.Sqlite;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;

namespace citygml2sqlite;

internal class Program
{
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
            string? pp = Path.GetDirectoryName(Environment.ProcessPath);
            foreach (var file in Directory.EnumerateFiles(pp ?? "", "*.obj"))
            {
                File.Delete(file);
            }
            foreach (var file in Directory.EnumerateFiles(pp ?? "", "*.svg"))
            {
                File.Delete(file);
            }
#endif

            var precision = new Precision(decimals, pointThreshold, planeThreshold);
            var dbPath = Path.Combine(gmlFolderPath, "BuildingParts.db");

            // Create SQLite database
            if (!BuildingPartSolid.WriteToSqlite(dbPath, out var connection))
            {
                Console.WriteLine("Error: Failed to create SQLite database.");
                return;
            }

            Console.WriteLine($"Database created at: {dbPath}");

            try
            {
                using (connection)
                {
                    // Find all .gml files in the folder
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

                        // Read CityGML file
                        var cityGmlFile = ReadCityGml.ReadCityGmlFile(precision, gmlFile, buildingFunctions);

                        // Write CityGmlFile to database
                        if (!BuildingPartSolid.WriteToSqlite(connection, cityGmlFile, out var cityGmlFileSqlId))
                        {
                            Console.WriteLine($"  Warning: Failed to write CityGmlFile to database.");
                            continue;
                        }

                        Console.WriteLine($"  CityGmlFile ID: {cityGmlFileSqlId}");

                        // Process each building
                        foreach (var building in cityGmlFile.Buildings)
                        {
                            Console.WriteLine($"  Building: {building.GmlId}");

                            // Write Building to database
                            if (!BuildingPartSolid.WriteToSqlite(connection, cityGmlFileSqlId, building, out var buildingSqlId))
                            {
                                Console.WriteLine($"    Warning: Failed to write Building to database.");
                                continue;
                            }

                            // Process each building part
                            foreach (var buildingPart in building.BuildingParts)
                            {
                                if (buildingPart.BuildingPartErrors == CityGmlElements.Errors.BuildingPartError.None)
                                {
#if DEBUG
                                    buildingPart.WriteObj(null, "original");
#endif
                                    // Try to heal valid building parts
                                    Console.Write($"    Healing BuildingPart: {buildingPart.PartGmlId ?? "unknown"}...");

                                    if (BuildingPartSolid.TryHeal(precision, connection, cityGmlFileSqlId, buildingSqlId, buildingPart))
                                    {
                                        Console.WriteLine(" ✓ Success");
                                    }
                                    else
                                    {
                                        Console.WriteLine(" ✗ Failed");
                                        // Write invalid building part to database
                                        if (!BuildingPartSolid.WriteToSqlite(connection, buildingSqlId, buildingPart))
                                        {
                                            Console.WriteLine($"      Error: Failed to write invalid BuildingPart to database.");
                                        }
                                    }
                                }
                                else
                                {
                                    // Write invalid building parts directly
                                    Console.WriteLine($"    Writing invalid BuildingPart: {buildingPart.PartGmlId ?? "unknown"}");
                                    if (!BuildingPartSolid.WriteToSqlite(connection, buildingSqlId, buildingPart))
                                    {
                                        Console.WriteLine($"      Error: Failed to write invalid BuildingPart to database.");
                                    }
                                }
                            }
                        }
                    }
                }

                Console.WriteLine();
                Console.WriteLine("Processing completed successfully.");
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

        // Parse optional parameters
        for (int i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--decimals=", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(arg.Substring(11), out decimals))
                    decimals = 3;
            }
            else if (arg.StartsWith("--point-threshold=", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(arg.Substring(18), CultureInfo.InvariantCulture, out pointThreshold))
                    pointThreshold = 0.001;
            }
            else if (arg.StartsWith("--plane-threshold=", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(arg.Substring(18), CultureInfo.InvariantCulture, out planeThreshold))
                    planeThreshold = 0.001;
            }
            else if (arg.StartsWith("--functions=", StringComparison.OrdinalIgnoreCase))
            {
                var functionsStr = arg.Substring(12);
                buildingFunctions = functionsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }

        return !string.IsNullOrEmpty(gmlFolderPath);
    }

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

using System.Xml;

using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

namespace CityGmlElements;

/// <summary>
/// Sequentielle Verarbeitung von CityGML-Dateien.
/// Es wird immer nur ein Building gleichzeitig verarbeitet.
/// </summary>
public static partial class WriteCityGml
{
    /// <summary>
    /// Liest, verändert und schreibt eine CityGML-Datei gebäudeweise.
    /// </summary>
    public static bool TryProcess(
        in Precision precision,
        string inputFilePath,
        string outputFilePath,
        string[] buildingFunctions,
        Func<Building, Building> editBuilding,
        out CityGmlFile result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        ArgumentNullException.ThrowIfNull(editBuilding);

        result = new CityGmlFile(
            Path.GetFileName(inputFilePath),
            [],
            QualityResult.NotValidated);

        if (!ReadCityGml.TryOpenCityGmlFile(
                in precision,
                inputFilePath,
                buildingFunctions,
                out var reader,
                out var inputFile))
        {
            result = inputFile;
            return false;
        }

        try
        {
            using (reader)
            using (var outputStream = new FileStream(
                       outputFilePath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 128 * 1024,
                       options: FileOptions.SequentialScan))
            using (var writer = new CityGmlWriter(outputStream))
            {
                while (reader.TryReadNext(out Building building))
                {
                    Building editedBuilding = editBuilding(building);
                    writer.WriteBuilding(editedBuilding);
                }

                writer.Complete();

                result = reader.Result;
                return reader.Succeeded;
            }
        }
        catch (IOException exception)
        {
            result = new CityGmlFile(
                Path.GetFileName(inputFilePath),
                [],
                CreateFailedQuality(
                    "XML_WRITE_FAILED",
                    exception.Message));

            return false;
        }
        catch (XmlException exception)
        {
            result = new CityGmlFile(
                Path.GetFileName(inputFilePath),
                [],
                CreateFailedQuality(
                    "XML_WRITE_FAILED",
                    exception.Message));

            return false;
        }
    }

    private static QualityResult CreateFailedQuality(
        string code,
        string detail)
    {
        var issue = new QualityIssue(
            code,
            QualitySeverity.Error,
            QualityStage.Export,
            new GeometryTarget(GeometryTargetKind.CityModel),
            [new QualityParameter("detail", detail)]);

        return new QualityResult(
            ValidationStatus.Failed,
            [issue],
            []);
    }
}
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using System.Xml;

namespace CityGmlElements;

/// <summary>Versionsneutraler CityGML-Reader für die in der Healing-Pipeline benötigte Building-Geometrie.</summary>
public static partial class ReadCityGml
{
    private const string GmlNamespace = "http://www.opengis.net/gml";

    /// <summary>
    /// Öffnet eine CityGML-Datei für die gebäudeweise Verarbeitung. Der Reader hält nie mehr als
    /// das aktuell gelesene <see cref="Building"/> im Speicher. Sein endgültiges Dateiergebnis steht
    /// nach dem Ende der Enumeration in <see cref="BuildingReader.Result"/>.
    /// </summary>
    public static bool TryOpenCityGmlFile(in Precision precision, string gmlFilePath,
        string[] buildingFunctions, out BuildingReader buildingReader, out CityGmlFile file)
    {
        buildingReader = null!;
        if (string.IsNullOrWhiteSpace(gmlFilePath) || !File.Exists(gmlFilePath))
        {
            file = new CityGmlFile(gmlFilePath ?? string.Empty, [],
                FailedFileQuality("IO_FILE_NOT_FOUND", gmlFilePath));
            return false;
        }

        var acceptedFunctions = buildingFunctions.Length == 0
            ? null
            : new HashSet<string>(buildingFunctions, StringComparer.OrdinalIgnoreCase);

        try
        {
            buildingReader = new BuildingReader(in precision, gmlFilePath, acceptedFunctions);
            file = buildingReader.Result;
            return true;
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            file = new CityGmlFile(Path.GetFileName(gmlFilePath), [],
                FailedFileQuality("XML_READ_FAILED", exception.Message));
            return false;
        }
    }

    /// <summary>
    /// Zustandsbehafteter Vorwärtsreader. Ein <c>false</c> von <see cref="TryReadNext"/> bedeutet
    /// entweder reguläres Dateiende (<see cref="Succeeded"/> ist dann <c>true</c>) oder einen
    /// Lese-/XML-Fehler. So kann der Aufrufer die gesamte Dateitransaktion atomar committen oder
    /// zurückrollen, ohne alle Buildings gleichzeitig vorzuhalten.
    /// </summary>
    public sealed class BuildingReader : IDisposable
    {
        private readonly Precision _precision;
        private readonly string _fileName;
        private readonly HashSet<string>? _acceptedFunctions;
        private readonly FileStream _stream;
        private readonly XmlReader _reader;
        private int _buildingCount;
        private bool _hasValidBuilding;
        private bool _completed;
        private bool _disposed;

        internal BuildingReader(in Precision precision, string path, HashSet<string>? acceptedFunctions)
        {
            _precision = precision;
            _fileName = Path.GetFileName(path);
            _acceptedFunctions = acceptedFunctions;
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, FileOptions.SequentialScan);
            try
            {
                _reader = XmlReader.Create(_stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    IgnoreComments = true,
                    IgnoreProcessingInstructions = true,
                    CloseInput = false,
                });
            }
            catch
            {
                _stream.Dispose();
                throw;
            }
            Result = new CityGmlFile(_fileName, [], QualityResult.NotValidated);
        }

        public bool Succeeded { get; private set; }

        public CityGmlFile Result { get; private set; }

        public bool TryReadNext(out Building building)
        {
            building = null!;
            if (_completed) return false;

            try
            {
                while (_reader.Read())
                {
                    if (_reader.NodeType != XmlNodeType.Element || _reader.LocalName != "Building"
                        || !_reader.NamespaceURI.Contains("citygml", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!TryReadBuilding(in _precision, _acceptedFunctions, _reader,
                        _buildingCount, out building))
                        continue;

                    _buildingCount++;
                    _hasValidBuilding |= building.IsValid;
                    return true;
                }

                CompleteSuccessfully();
            }
            catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
            {
                CompleteWithFailure("XML_READ_FAILED", exception.Message);
            }
            return false;
        }

        public void Dispose()
        {
            if (!_completed)
                CompleteWithFailure("XML_READ_ABORTED", "CityGML reading was stopped before the end of the file.");
            DisposeResources();
        }

        private void CompleteSuccessfully()
        {
            var issues = new List<QualityIssue>();
            if (_buildingCount == 0 || !_hasValidBuilding)
                issues.Add(Issue("SE_CITYMODEL_NO_VALID_BUILDINGS", GeometryTargetKind.CityModel));
            Result = new CityGmlFile(_fileName, [], CreateQuality(issues, []));
            Succeeded = true;
            _completed = true;
            DisposeResources();
        }

        private void CompleteWithFailure(string code, string? detail)
        {
            Result = new CityGmlFile(_fileName, [], FailedFileQuality(code, detail));
            Succeeded = false;
            _completed = true;
            DisposeResources();
        }

        private void DisposeResources()
        {
            if (_disposed) return;
            _disposed = true;
            _reader.Dispose();
            _stream.Dispose();
        }
    }

    private static PosList InvalidPosList(string code, string id, int surface, int geometryIndex, int posListIndex)
        => new(new QualityResult(ValidationStatus.Invalid,
            [Issue(code, GeometryTargetKind.PosList, id, surface, geometryIndex, posListIndex)], []));

    private static void AddBuildingPartStructureIssues(Surface[] surfaces, string id, List<QualityIssue> issues)
    {
        int validCount = 0;
        bool hasWall = false;
        bool hasGround = false;
        bool hasRoof = false;
        foreach (var surface in surfaces)
        {
            if (!surface.Quality.IsValid) continue;
            validCount++;
            switch (surface.SurfaceType)
            {
                case SurfaceType.Ground: hasGround = true; break;
                case SurfaceType.Roof: hasRoof = true; break;
                case SurfaceType.Wall: hasWall = true; break;
            }
        }
        if (validCount == 0) issues.Add(Issue(QualityCodes.BuildingPartNoValidSurfaces, GeometryTargetKind.BuildingPart, id));
        if (!hasGround)
            issues.Add(Issue(QualityCodes.BuildingPartMissingGround, GeometryTargetKind.BuildingPart, id));
        if (!hasRoof)
            issues.Add(Issue(QualityCodes.BuildingPartMissingRoof, GeometryTargetKind.BuildingPart, id));
        if (!hasWall)
            issues.Add(Issue(QualityCodes.BuildingPartTooFewWalls, GeometryTargetKind.BuildingPart, id));
    }

    private static string EnsureId(string? value, string fallback, GeometryTargetKind kind,
        List<QualityIssue> issues, List<RepairAction> repairs)
    {
        if (!string.IsNullOrWhiteSpace(value)) return value;
        var target = new GeometryTarget(kind, fallback);
        issues.Add(new QualityIssue(QualityCodes.MissingGmlId, QualitySeverity.Warning,
            QualityStage.Import, target, []));
        repairs.Add(new RepairAction(QualityCodes.GeneratedGmlId, RepairOutcome.Applied,
            QualityStage.Import, target, [QualityCodes.MissingGmlId], []));
        return fallback;
    }

    private static string NormalizeFunction(string value)
    {
        value = value.Trim();
        int underscore = value.LastIndexOf('_');
        return underscore >= 0 && underscore + 1 < value.Length ? value[(underscore + 1)..] : value;
    }

    private static QualityResult CreateQuality(List<QualityIssue> issues, List<RepairAction> repairs)
    {
        var status = ValidationStatus.Valid;
        foreach (var issue in issues)
        {
            if (issue.Severity != QualitySeverity.Error) continue;
            status = ValidationStatus.Invalid;
            break;
        }
        return new QualityResult(status, [.. issues], [.. repairs]);
    }

    private static QualityIssue Issue(string code, GeometryTargetKind kind, string? id = null,
        int surface = -1, int geometryIndex = -1, int posListIndex = -1)
        => new(code, QualitySeverity.Error, QualityStage.Import,
            new GeometryTarget(kind, id, surface, geometryIndex, posListIndex), []);

    private static QualityResult FailedFileQuality(string code, string? detail)
        => new(ValidationStatus.Failed,
            [new QualityIssue(code, QualitySeverity.Error, QualityStage.Import,
                new GeometryTarget(GeometryTargetKind.CityModel),
                detail is null ? [] : [new QualityParameter("detail", detail)])], []);
}

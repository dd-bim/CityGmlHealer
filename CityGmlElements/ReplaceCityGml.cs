using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;
using System.Text.RegularExpressions;
using System.Xml;

namespace CityGmlElements;

/// <summary>
/// Sequentieller CityGML-Replacement-Workflow.
/// Die Original-XML-Struktur bleibt erhalten; geändert wird nur das
/// Building, für das eine Ersatzgeometrie geliefert wird.
/// </summary>
public static partial class ReplaceCityGml
{
    private const string GmlNamespace =
        "http://www.opengis.net/gml";
    private const string XLinkNamespace = 
        "http://www.w3.org/1999/xlink";

    private static readonly Regex CityGmlCoreNamespaceRegex =
        new(
            @"^https?://(?:www\.)?opengis\.net/citygml/\d+(?:\.\d+)?$",
            RegexOptions.Compiled |
            RegexOptions.CultureInvariant);

    private static readonly Regex CityGmlBuildingNamespaceRegex =
        new(
            @"^https?://(?:www\.)?opengis\.net/citygml/building/\d+(?:\.\d+)?$",
            RegexOptions.Compiled |
            RegexOptions.CultureInvariant);

    private static bool IsCityGmlCoreNamespace(
        string namespaceUri)
    {
        return CityGmlCoreNamespaceRegex.IsMatch(
            namespaceUri);
    }

    private static bool IsCityGmlBuildingNamespace(
        string namespaceUri)
    {
        return CityGmlBuildingNamespaceRegex.IsMatch(
            namespaceUri);
    }

    private static bool ContainsXlinkHref(
        string inputFilePath)
    {
        using var reader = XmlReader.Create(
            inputFilePath,
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true
            });

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element ||
                !reader.HasAttributes)
            {
                continue;
            }

            if (reader.GetAttribute("href", XLinkNamespace) is not null)
                return true;
        }

        return false;
    }


    /// <summary>
    /// Liest und schreibt eine CityGML-Datei sequentiell.
    /// Es wird immer nur das aktuelle cityObjectMember im Speicher gehalten.
    /// </summary>
    public static bool TryProcess(
    in Precision precision,
    string inputFilePath,
    string outputFilePath,
    string[] buildingFunctions,
    Func<string, Building?> findReplacement,
    out ReplaceCityGmlResult result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        ArgumentNullException.ThrowIfNull(findReplacement);

        if (ContainsXlinkHref(inputFilePath))
        {
            return TryProcessWithXmlDocument(
                inputFilePath,
                outputFilePath,
                findReplacement,
                out result);
        }

        return TryProcessStreaming(
            inputFilePath,
            outputFilePath,
            findReplacement,
            out result);
    }

    static ReplaceCityGmlResult CreateFailedResult(
        string inputFilePath,
        string code,
        string detail)
    {
        return new ReplaceCityGmlResult(
            Path.GetFileName(inputFilePath),
            0,
            0,
            CreateFailedQuality(code, detail));
    }

    public static bool TryProcessStreaming(
        string inputFilePath,
        string outputFilePath,
        Func<string, Building?> findReplacement,
        out ReplaceCityGmlResult result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        ArgumentNullException.ThrowIfNull(findReplacement);

        result = new ReplaceCityGmlResult(
            Path.GetFileName(inputFilePath),
            0,
            0,
            QualityResult.NotValidated);

        try
        {
            using var input = XmlReader.Create(
                inputFilePath,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    IgnoreComments = false,
                    IgnoreProcessingInstructions = false,
                    CloseInput = true
                });

            using var outputStream = new FileStream(
                outputFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                options: FileOptions.SequentialScan);

            using var output = XmlWriter.Create(
                outputStream,
                new XmlWriterSettings
                {
                    Indent = true,
                    Encoding = new System.Text.UTF8Encoding(false),
                    CloseOutput = false
                });

            int buildingsRead = 0;
            int buildingsReplaced = 0;

            output.WriteStartDocument();

            while (input.Read())
            {
                if (input.NodeType != XmlNodeType.Element)
                    continue;

                ProcessElement(
                    input,
                    output,
                    findReplacement,
                    ref buildingsRead,
                    ref buildingsReplaced);
            }

            output.WriteEndDocument();
            output.Flush();

            result = new ReplaceCityGmlResult(
                Path.GetFileName(inputFilePath),
                buildingsRead,
                buildingsReplaced,
                QualityResult.Valid);

            return true;
        }
        catch (XmlException exception)
        {
            result = CreateFailedResult(
                inputFilePath,
                "XML_REPLACE_FAILED",
                exception.Message);

            return false;
        }
        catch (IOException exception)
        {
            result = CreateFailedResult(
                inputFilePath,
                "XML_REPLACE_FAILED",
                exception.Message);

            return false;
        }
    }

    private static bool TryProcessWithXmlDocument(
    string inputFilePath,
    string outputFilePath,
    Func<string, Building?> findReplacement,
    out ReplaceCityGmlResult result)
    {
        result = new ReplaceCityGmlResult(
            Path.GetFileName(inputFilePath),
            0,
            0,
            QualityResult.NotValidated);

        try
        {
            var document = new XmlDocument
            {
                PreserveWhitespace = false
            };

            document.Load(inputFilePath);

            Dictionary<string, XmlElement> elementsById =
                BuildGmlIdIndex(document);

            int buildingsRead = 0;
            int buildingsReplaced = 0;

            XmlNodeList buildingElements =
                document.SelectNodes(
                    "//*[local-name()='Building']")!;

            foreach (XmlElement buildingElement in buildingElements)
            {
                string buildingGmlId =
                    buildingElement.GetAttribute("id", GmlNamespace);

                if (string.IsNullOrWhiteSpace(buildingGmlId))
                    continue;

                buildingsRead++;

                Building? replacement =
                    findReplacement(buildingGmlId);

                if (replacement is null)
                    continue;

                ReplaceBuildingGeometryWithLookup(
                    buildingElement,
                    replacement,
                    elementsById);

                buildingsReplaced++;
            }

            RemoveUnusedXlinkTargets(document);
            XmlWriter writer = XmlWriter.Create(
                outputFilePath,
                new XmlWriterSettings
                {
                    Indent = true,
                    NewLineHandling = NewLineHandling.Replace
                });
            document.Save(writer);
            writer.Close();

            result = new ReplaceCityGmlResult(
                Path.GetFileName(inputFilePath),
                buildingsRead,
                buildingsReplaced,
                QualityResult.Valid);

            return true;
        }
        catch (XmlException exception)
        {
            result = CreateFailedResult(
                inputFilePath,
                "XML_REPLACE_FAILED",
                exception.Message);

            return false;
        }
        catch (IOException exception)
        {
            result = CreateFailedResult(
                inputFilePath,
                "XML_REPLACE_FAILED",
                exception.Message);

            return false;
        }
    }

    private static Dictionary<string, XmlElement> BuildGmlIdIndex(
    XmlDocument document)
    {
        var result = new Dictionary<string, XmlElement>(
            StringComparer.Ordinal);

        XmlNodeList elements =
            document.SelectNodes(
                "//*[@gml:id]",
                CreateNamespaceManager(document))!;

        foreach (XmlElement element in elements)
        {
            string id =
                element.GetAttribute("id", GmlNamespace);

            if (!string.IsNullOrWhiteSpace(id))
                result[id] = element;
        }

        return result;
    }

    private static XmlNamespaceManager CreateNamespaceManager(
        XmlDocument document)
    {
        var namespaces = new XmlNamespaceManager(
            document.NameTable);

        namespaces.AddNamespace("gml", GmlNamespace);
        namespaces.AddNamespace("xlink", XLinkNamespace);

        return namespaces;
    }

    private static void RemoveUnusedXlinkTargets(
    XmlDocument document)
    {
        var existingIds =
            new HashSet<string>(
                StringComparer.Ordinal);

        foreach (XmlElement element in
                 document.GetElementsByTagName("*"))
        {
            XmlAttribute? idAttribute =
                GetAttributeByLocalName(
                    element,
                    "id");

            if (idAttribute is not null &&
                !string.IsNullOrWhiteSpace(
                    idAttribute.Value))
            {
                existingIds.Add(idAttribute.Value);
            }
        }

        var referencesToRemove =
            new List<XmlElement>();

        foreach (XmlElement element in
                 document.GetElementsByTagName("*"))
        {
            if (element.LocalName != "surfaceMember")
                continue;

            XmlAttribute? hrefAttribute =
                GetAttributeByLocalName(
                    element,
                    "href");

            if (hrefAttribute is null)
                continue;

            string href = hrefAttribute.Value;

            // Externe Referenzen bleiben unverändert.
            if (!href.StartsWith(
                    "#",
                    StringComparison.Ordinal))
            {
                continue;
            }

            string targetId = href[1..];

            if (string.IsNullOrWhiteSpace(targetId) ||
                !existingIds.Contains(targetId))
            {
                referencesToRemove.Add(element);
            }
        }

        foreach (XmlElement reference in referencesToRemove)
        {
            reference.ParentNode?.RemoveChild(reference);
        }
    }

    private static XmlAttribute? GetAttributeByLocalName(
        XmlElement element,
        string localName)
    {
        foreach (XmlAttribute attribute in element.Attributes)
        {
            if (attribute.LocalName.Equals(
                    localName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return attribute;
            }
        }

        return null;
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

/// <summary>
/// Ergebnis des sequentiellen Replacement-Workflows.
/// </summary>
public sealed record ReplaceCityGmlResult(
    string Filename,
    int BuildingsRead,
    int BuildingsReplaced,
    QualityResult Quality)
{
    public bool IsValid => Quality.IsValid;

    public string Log => Quality.ToLogString();
}
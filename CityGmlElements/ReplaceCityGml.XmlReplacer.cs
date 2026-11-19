using CityGmlElements.Elements;
using System.Globalization;
using System.Runtime.Intrinsics;
using System.Xml;
using System.Xml.Linq;

namespace CityGmlElements
{
    public static partial class ReplaceCityGml
    {
        private enum StructureRelation
        {
            Same,
            AddOnly,
            RemoveOnly,
            Ambiguous
        }

        private static StructureRelation ComparePartStructure(
            IReadOnlyDictionary<string, XmlElement> sourceParts,
            IReadOnlyList<BuildingPart> replacementParts)
        {
            bool sourceHasParts =
                sourceParts.Count > 0;

            bool replacementHasParts =
                replacementParts.Any(
                    static part =>
                        !string.IsNullOrWhiteSpace(
                            part.PartGmlId));

            // Unterschiedliche Hierarchie:
            //
            // XML: Building direkt
            // SQL: Building mit BuildingParts
            //
            // oder umgekehrt.
            if (sourceHasParts != replacementHasParts)
            {
                return StructureRelation.Ambiguous;
            }

            HashSet<string> sourceIds =
                sourceParts.Keys.ToHashSet(
                    StringComparer.Ordinal);

            HashSet<string> replacementIds =
                replacementParts
                    .Select(static part => part.PartGmlId)
                    .Where(static id =>
                        !string.IsNullOrWhiteSpace(id))
                    .Cast<string>()
                    .ToHashSet(StringComparer.Ordinal);

            bool hasMissingSqlParts =
                replacementIds.Except(sourceIds).Any();

            bool hasAdditionalXmlParts =
                sourceIds.Except(replacementIds).Any();

            if (hasMissingSqlParts && hasAdditionalXmlParts)
                return StructureRelation.Ambiguous;

            if (hasMissingSqlParts)
                return StructureRelation.AddOnly;

            if (hasAdditionalXmlParts)
                return StructureRelation.RemoveOnly;

            return StructureRelation.Same;
        }

        private static void ReplaceBuildingGeometryWithLookup(
            XmlElement buildingElement,
            Building replacement,
            IReadOnlyDictionary<string, XmlElement> elementsById)
        {
            Dictionary<string, XmlElement> sourceParts =
                FindBuildingParts(buildingElement);

            BuildingPart[] replacementParts =
                replacement.BuildingParts;

            StructureRelation relation =
                ComparePartStructure(
                    sourceParts,
                    replacementParts);

            // Wenn Merge/Split oder eine nicht eindeutig
            // auflösbare Strukturänderung vorliegt.
            if (relation == StructureRelation.Ambiguous)
            {
                ReplaceEntireBuildingGeometry(
                    buildingElement,
                    replacementParts);

                return;
            }

            if (relation == StructureRelation.AddOnly)
            {
                AddMissingBuildingParts(
                    buildingElement,
                    sourceParts,
                    replacementParts);

                sourceParts =
                    FindBuildingParts(buildingElement);
            }
            else if (relation == StructureRelation.RemoveOnly)
            {
                RemoveAdditionalBuildingParts(
                    buildingElement,
                    sourceParts,
                    replacementParts);

                sourceParts =
                    FindBuildingParts(buildingElement);
            }

            foreach (BuildingPart replacementPart
                     in replacementParts)
            {
                XmlElement targetElement;

                if (string.IsNullOrWhiteSpace(
                        replacementPart.PartGmlId))
                {
                    targetElement = buildingElement;
                }
                else if (!sourceParts.TryGetValue(
                             replacementPart.PartGmlId,
                             out targetElement!))
                {
                    // Der Part wurde gerade hinzugefügt.
                    targetElement =
                        AddBuildingPart(
                            buildingElement,
                            replacementPart);
                }

                ReconcilePartGeometry(
                    targetElement,
                    replacementPart,
                    elementsById);
            }
        }

        private static void ReconcilePartGeometry(
            XmlElement targetElement,
            BuildingPart replacementPart,
            IReadOnlyDictionary<string, XmlElement> elementsById)
        {
            Dictionary<string, XmlElement> sourceSurfaces =
                FindSurfaceElements(targetElement);

            HashSet<string> replacementSurfaceIds =
                replacementPart.Surfaces
                    .Select(static surface => surface.GmlId)
                    .ToHashSet(StringComparer.Ordinal);

            // XML-Surfaces entfernen, die in SQL nicht mehr existieren.
            foreach ((string surfaceId, XmlElement surfaceElement)
                     in sourceSurfaces)
            {
                if (replacementSurfaceIds.Contains(surfaceId))
                    continue;

                RemoveSurfaceContainer(surfaceElement);
            }

            int globalPosListIndex = 0;

            foreach (Surface replacementSurface
                     in replacementPart.Surfaces)
            {
                if (sourceSurfaces.TryGetValue(
                        replacementSurface.GmlId,
                        out XmlElement? sourceSurface))
                {
                    ReconcileSurfaceGeometry(
                        sourceSurface,
                        replacementPart,
                        replacementSurface,
                        globalPosListIndex,
                        elementsById);
                }
                else
                {
                    // SQL-Surface fehlt im XML.
                    AddSurface(
                        targetElement,
                        replacementPart,
                        replacementSurface,
                        globalPosListIndex);
                }

                globalPosListIndex +=
                    replacementSurface.Geometry.PosLists.Length;
            }

            RebuildLod2Solid(targetElement);
        }

        private static void ReconcileSurfaceGeometry(
            XmlElement sourceSurface,
            BuildingPart replacementPart,
            Surface replacementSurface,
            int globalPosListIndex,
            IReadOnlyDictionary<string, XmlElement> elementsById)
        {
            List<XmlElement> existingPosLists =
                FindReferencedPositionLists(
                    sourceSurface,
                    elementsById);

            int replacementPosListCount =
                replacementSurface.Geometry.PosLists.Length;

            if (existingPosLists.Count ==
                replacementPosListCount)
            {
                // Schneller 1:1-Pfad:
                // Surface-Struktur und Anzahl der Ringe stimmen überein.
                for (int index = 0;
                     index < replacementPosListCount;
                     index++)
                {
                    existingPosLists[index].InnerText =
                        CreatePosListValue(
                            replacementPart,
                            globalPosListIndex + index);
                }

                return;
            }

            // Nur diese Surface vollständig neu aufbauen.
            // Die äußere WallSurface/RoofSurface/GroundSurface
            // und deren Attribute bleiben erhalten.
            ReplaceSurfaceGeometry(
                sourceSurface,
                replacementPart,
                replacementSurface,
                globalPosListIndex);
        }

        private static Dictionary<string, XmlElement> FindSurfaceElements(
            XmlElement targetElement)
        {
            var result =
                new Dictionary<string, XmlElement>(
                    StringComparer.Ordinal);

            foreach (XmlNode node in targetElement.SelectNodes(".//*")!)
            {
                if (node is not XmlElement surface ||
                    surface.LocalName is not
                        ("WallSurface" or
                         "RoofSurface" or
                         "GroundSurface" or
                         "ClosureSurface"))
                {
                    continue;
                }

                string id =
                    surface.GetAttribute(
                        "id",
                        GmlNamespace);

                if (!string.IsNullOrWhiteSpace(id))
                {
                    result[id] = surface;
                }
            }

            return result;
        }

        private static void AddSurface(
            XmlElement targetElement,
            BuildingPart replacementPart,
            Surface replacementSurface,
            int globalPosListIndex)
        {
            XmlDocument document =
                targetElement.OwnerDocument
                ?? throw new InvalidOperationException(
                    "Das Ziel-Element besitzt kein OwnerDocument.");

            XmlElement boundedBy =
                CreateBoundedBy(
                    document,
                    targetElement,
                    replacementPart,
                    replacementSurface,
                    globalPosListIndex);

            targetElement.AppendChild(boundedBy);
        }

        private static void RemoveSurfaceContainer(
            XmlElement surfaceElement)
        {
            XmlNode? boundedBy =
                surfaceElement.ParentNode;

            if (boundedBy is not XmlElement ||
                boundedBy.LocalName != "boundedBy")
            {
                return;
            }

            XmlNode? parent =
                boundedBy.ParentNode;

            parent?.RemoveChild(boundedBy);
        }

        private static void ReplaceSurfaceGeometry(
            XmlElement sourceSurface,
            BuildingPart replacementPart,
            Surface replacementSurface,
            int globalPosListIndex)
        {
            XmlDocument document =
                sourceSurface.OwnerDocument
                ?? throw new InvalidOperationException(
                    "Die Surface besitzt kein OwnerDocument.");

            var oldGeometry =
                sourceSurface.ChildNodes
                    .OfType<XmlElement>()
                    .Where(IsGeometryElement)
                    .ToList();

            foreach (XmlElement geometry in oldGeometry)
            {
                sourceSurface.RemoveChild(geometry);
            }

            XmlElement generatedBoundedBy =
                CreateBoundedBy(
                    document,
                    sourceSurface,
                    replacementPart,
                    replacementSurface,
                    globalPosListIndex);

            XmlElement generatedSurface =
                generatedBoundedBy.ChildNodes
                    .OfType<XmlElement>()
                    .First();

            foreach (XmlElement geometry in
                     generatedSurface.ChildNodes
                         .OfType<XmlElement>()
                         .Where(IsGeometryElement)
                         .ToList())
            {
                sourceSurface.AppendChild(
                    document.ImportNode(
                        geometry,
                        deep: true));
            }
        }

        private static void AddMissingBuildingParts(
            XmlElement buildingElement,
            IReadOnlyDictionary<string, XmlElement> sourceParts,
            IReadOnlyList<BuildingPart> replacementParts)
        {
            foreach (BuildingPart replacementPart in replacementParts)
            {
                if (string.IsNullOrWhiteSpace(
                        replacementPart.PartGmlId))
                {
                    continue;
                }

                if (sourceParts.ContainsKey(
                        replacementPart.PartGmlId))
                {
                    continue;
                }

                AddBuildingPart(
                    buildingElement,
                    replacementPart);
            }
        }

        private static XmlElement AddBuildingPart(
            XmlElement buildingElement,
            BuildingPart part)
        {
            ArgumentNullException.ThrowIfNull(buildingElement);
            ArgumentNullException.ThrowIfNull(part);

            if (string.IsNullOrWhiteSpace(part.PartGmlId))
            {
                throw new ArgumentException(
                    "Ein BuildingPart benötigt eine PartGmlId.",
                    nameof(part));
            }

            XmlDocument document =
                buildingElement.OwnerDocument
                ?? throw new InvalidOperationException(
                    "Das Building besitzt kein OwnerDocument.");

            string buildingNamespace =
                buildingElement.NamespaceURI;

            string buildingPrefix =
                buildingElement.Prefix;

            XmlElement consistsOfBuildingPart =
                document.CreateElement(
                    buildingPrefix,
                    "consistsOfBuildingPart",
                    buildingNamespace);

            XmlElement buildingPart =
                document.CreateElement(
                    buildingPrefix,
                    "BuildingPart",
                    buildingNamespace);

            WriteGmlId(
                buildingPart,
                part.PartGmlId);

            AppendGenericAttributes(
                document,
                buildingPart,
                part.Attributes);

            consistsOfBuildingPart.AppendChild(
                buildingPart);

            buildingElement.AppendChild(
                consistsOfBuildingPart);

            return buildingPart;
        }

        private static void RemoveAdditionalBuildingParts(
            XmlElement buildingElement,
            IReadOnlyDictionary<string, XmlElement> sourceParts,
            IReadOnlyList<BuildingPart> replacementParts)
        {
            HashSet<string> replacementIds =
                replacementParts
                    .Select(static part => part.PartGmlId)
                    .Where(static id =>
                        !string.IsNullOrWhiteSpace(id))
                    .Cast<string>()
                    .ToHashSet(StringComparer.Ordinal);

            foreach ((string sourcePartId, XmlElement sourcePart)
                     in sourceParts)
            {
                if (replacementIds.Contains(sourcePartId))
                    continue;

                // Erwartete Struktur:
                // Building
                // └── consistsOfBuildingPart
                //     └── BuildingPart
                if (sourcePart.ParentNode is not XmlElement wrapper ||
                    wrapper.LocalName !=
                        "consistsOfBuildingPart")
                {
                    continue;
                }

                buildingElement.RemoveChild(wrapper);
            }
        }

        private static void ProcessCityObjectMember(
        XmlReader reader,
        XmlWriter writer,
        Func<string, Building?> findReplacement,
        ref int buildingsRead,
        ref int buildingsReplaced)
        {
            using XmlReader subtree = reader.ReadSubtree();

            var document = new XmlDocument
            {
                PreserveWhitespace = true
            };

            XmlNode? node = document.ReadNode(subtree);

            if (node is not XmlElement cityObjectMember)
                return;

            XmlElement? buildingElement = FindBuilding(cityObjectMember);

            if (buildingElement is null)
            {
                node.WriteTo(writer);
                return;
            }

            string? buildingGmlId =
                buildingElement.GetAttribute("id", GmlNamespace);

            if (string.IsNullOrWhiteSpace(buildingGmlId))
            {
                node.WriteTo(writer);
                return;
            }

            buildingsRead++;

            Building? replacement =
                findReplacement(buildingGmlId);

            if (replacement is null)
            {
                // Kein gültiger Ersatz: Original unverändert schreiben.
                node.WriteTo(writer);
                return;
            }

            ReplaceBuildingGeometry(
                buildingElement,
                replacement);

            buildingsReplaced++;
            node.WriteTo(writer);
        }

        private static XmlElement? FindBuilding(
        XmlElement cityObjectMember)
        {
            foreach (XmlNode child in cityObjectMember.ChildNodes)
            {
                if (child is not XmlElement element)
                    continue;

                if (element.LocalName == "Building" &&
                    IsCityGmlBuildingNamespace(element.NamespaceURI))
                {
                    return element;
                }
            }

            return null;
        }

        private static void ProcessElement(
            XmlReader reader,
            XmlWriter writer,
            Func<string, Building?> findReplacement,
            ref int buildingsRead,
            ref int buildingsReplaced)
        {
            writer.WriteStartElement(
                reader.Prefix,
                reader.LocalName,
                reader.NamespaceURI);

            if (reader.HasAttributes)
            {
                while (reader.MoveToNextAttribute())
                {
                    writer.WriteAttributeString(
                        reader.Prefix,
                        reader.LocalName,
                        reader.NamespaceURI,
                        reader.Value);
                }

                reader.MoveToElement();
            }

            if (reader.IsEmptyElement)
            {
                writer.WriteEndElement();
                return;
            }

            int depth = reader.Depth;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement &&
                    reader.Depth == depth)
                {
                    break;
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.LocalName == "cityObjectMember" &&
                        IsCityGmlCoreNamespace(reader.NamespaceURI))
                    {
                        ProcessCityObjectMember(
                            reader,
                            writer,
                            findReplacement,
                            ref buildingsRead,
                            ref buildingsReplaced);

                        continue;
                    }

                    ProcessElement(
                        reader,
                        writer,
                        findReplacement,
                        ref buildingsRead,
                        ref buildingsReplaced);

                    continue;
                }

                WriteNodeContent(
                    reader,
                    writer);
            }

            writer.WriteEndElement();
        }

       

        private static Dictionary<string, XmlElement> FindBuildingParts(
            XmlElement buildingElement)
        {
            var result =
                new Dictionary<string, XmlElement>(
                    StringComparer.Ordinal);

            foreach (XmlNode child in buildingElement.ChildNodes)
            {
                if (child is not XmlElement consistsOfBuildingPart ||
                    consistsOfBuildingPart.LocalName !=
                        "consistsOfBuildingPart")
                {
                    continue;
                }

                foreach (XmlNode node
                         in consistsOfBuildingPart.ChildNodes)
                {
                    if (node is not XmlElement partElement ||
                        partElement.LocalName != "BuildingPart" ||
                        !IsCityGmlBuildingNamespace(
                            partElement.NamespaceURI))
                    {
                        continue;
                    }

                    string partId =
                        partElement.GetAttribute(
                            "id",
                            GmlNamespace);

                    if (!string.IsNullOrWhiteSpace(partId))
                    {
                        result[partId] = partElement;
                    }
                }
            }

            return result;
        }

        private static void ReplaceEntireBuildingGeometry(
            XmlElement buildingElement,
            IReadOnlyList<BuildingPart> replacementParts)
        {
            XmlDocument document =
                buildingElement.OwnerDocument
                ?? throw new InvalidOperationException(
                    "Das Building besitzt kein OwnerDocument.");

            RemoveExistingGeometryAndBuildingParts(
                buildingElement);

            foreach (BuildingPart replacementPart in replacementParts)
            {
                XmlElement targetElement;

                if (string.IsNullOrWhiteSpace(
                        replacementPart.PartGmlId))
                {
                    targetElement = buildingElement;
                }
                else
                {
                    targetElement =
                        AddBuildingPart(
                            buildingElement,
                            replacementPart);
                }

                AppendSurfaces(
                    document,
                    targetElement,
                    replacementPart);

                RebuildLod2Solid(targetElement);
            }
        }

        private static void RemoveExistingGeometryAndBuildingParts(
            XmlElement buildingElement)
        {
            var elementsToRemove =
                new List<XmlElement>();

            foreach (XmlNode child in buildingElement.ChildNodes)
            {
                if (child is not XmlElement element)
                    continue;

                bool isBuildingPart =
                    element.LocalName ==
                    "consistsOfBuildingPart";

                bool isGeometry =
                    IsGeometryElement(element);

                if (isBuildingPart || isGeometry)
                {
                    elementsToRemove.Add(element);
                }
            }

            foreach (XmlElement element in elementsToRemove)
            {
                buildingElement.RemoveChild(element);
            }
        }

        private static bool IsGeometryElement(
            XmlElement element)
        {
            return element.LocalName is
                "boundedBy" or
                "lod2Solid" or
                "lod2MultiSurface" or
                "lod3Solid" or
                "lod3MultiSurface";
        }


        private static List<XmlElement> FindReferencedPositionLists(
            XmlElement targetElement,
            IReadOnlyDictionary<string, XmlElement> elementsById)
        {
            XmlDocument document =
                targetElement.OwnerDocument
                ?? throw new InvalidOperationException(
                    "Das XML-Element besitzt kein OwnerDocument.");

            XmlNamespaceManager namespaces =
                CreateNamespaceManager(document);

            var result = new List<XmlElement>();

            XmlNodeList surfaceMembers =
                targetElement.SelectNodes(
                    ".//gml:surfaceMember",
                    namespaces)!;

            foreach (XmlElement surfaceMember in surfaceMembers)
            {
                XmlElement? polygon =
                    ResolveSurfaceMember(
                        surfaceMember,
                        elementsById,
                        namespaces);

                if (polygon is null)
                    continue;

                XmlNodeList posLists =
                    polygon.SelectNodes(
                        ".//gml:posList",
                        namespaces)!;

                foreach (XmlElement posList in posLists)
                {
                    // Verhindert doppelte Einträge bei mehrfachen Referenzen.
                    if (!result.Contains(posList))
                        result.Add(posList);
                }
            }

            return result;
        }

        private static XmlElement? ResolveSurfaceMember(
            XmlElement surfaceMember,
            IReadOnlyDictionary<string, XmlElement> elementsById,
            XmlNamespaceManager namespaces)
        {
            string href =
                surfaceMember.GetAttribute(
                    "href",
                    XLinkNamespace);

            if (!string.IsNullOrWhiteSpace(href))
            {
                if (!href.StartsWith(
                    "#",
                    StringComparison.Ordinal))
                {
                    // Externe Referenzen werden hier nicht unterstützt.
                    return null;
                }

                string id = href[1..];

                return elementsById.TryGetValue(
                    id,
                    out XmlElement? referencedElement)
                        ? referencedElement
                        : null;
            }

            return surfaceMember.SelectSingleNode(
                "./gml:Polygon",
                namespaces) as XmlElement;
        }

        private static void WriteNodeContent(
            XmlReader reader,
            XmlWriter writer)
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Text:
                    writer.WriteString(reader.Value);
                    break;

                case XmlNodeType.CDATA:
                    writer.WriteCData(reader.Value);
                    break;

                case XmlNodeType.Comment:
                    writer.WriteComment(reader.Value);
                    break;

                case XmlNodeType.ProcessingInstruction:
                    writer.WriteProcessingInstruction(
                        reader.Name,
                        reader.Value);
                    break;

                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    writer.WriteWhitespace(reader.Value);
                    break;

                case XmlNodeType.XmlDeclaration:
                    // Wird bereits durch WriteStartDocument()
                    // geschrieben.
                    break;
            }
        }

        private static void ReplaceBuildingGeometry(
            XmlElement buildingElement,
            Building replacement)
        {
            foreach (BuildingPart part in replacement.BuildingParts)
            {
                if (!part.HasValidLayout())
                    continue;

                ReplaceCoordinatesInExistingGeometry(
                    buildingElement,
                    part);
            }
        }

        private static XmlNodeList FindPositionLists(
            XmlElement buildingElement)
        {
            var namespaceManager = new XmlNamespaceManager(
                buildingElement.OwnerDocument!.NameTable);

            namespaceManager.AddNamespace("gml", GmlNamespace);

            return buildingElement.SelectNodes(
                ".//gml:posList",
                namespaceManager)!;
        }

        private static void ReplaceCoordinatesInExistingGeometry(
            XmlElement buildingElement,
            BuildingPart replacementPart)
        {
            XmlNodeList existingPosLists =
                FindPositionLists(buildingElement);

            int replacementIndex = 0;

            for (int surfaceIndex = 0;
                 surfaceIndex < replacementPart.Surfaces.Length;
                 surfaceIndex++)
            {
                Surface surface =
                    replacementPart.Surfaces[surfaceIndex];

                SurfaceGeometry geometry =
                    surface.Geometry;

                for (int posListIndex = 0;
                     posListIndex < geometry.PosLists.Length;
                     posListIndex++)
                {
                    if (replacementIndex >= existingPosLists.Count)
                    {
                        throw new InvalidOperationException(
                            "Die Ersatzgeometrie enthält mehr posLists " +
                            "als die bestehende XML-Struktur.");
                    }

                    XmlElement existingPosList =
                        (XmlElement)existingPosLists[replacementIndex++];

                    string coordinates =
                        CreatePosListValue(
                            replacementPart,
                            posListIndex);

                    existingPosList.InnerText = coordinates;
                }
            }
        }

        private static void AppendSurfaces(
            XmlDocument document,
            XmlElement targetElement,
            BuildingPart part)
        {
            if (!part.HasValidLayout())
                return;

            int globalPosListIndex = 0;

            for (int surfaceIndex = 0;
                 surfaceIndex < part.Surfaces.Length;
                 surfaceIndex++)
            {
                Surface surface =
                    part.Surfaces[surfaceIndex];

                SurfaceGeometry geometry =
                    surface.Geometry;

                if (!geometry.Quality.IsValid ||
                    geometry.PosLists.Length == 0)
                {
                    globalPosListIndex +=
                        geometry.PosLists.Length;

                    continue;
                }

                XmlElement boundedBy =
                    CreateBoundedBy(
                        document,
                        targetElement,
                        part,
                        surface,
                        globalPosListIndex);

                targetElement.AppendChild(boundedBy);

                globalPosListIndex +=
                    geometry.PosLists.Length;
            }
        }

        private static XmlElement CreateBoundedBy(
            XmlDocument document,
            XmlElement targetElement,
            BuildingPart part,
            Surface surface,
            int globalPosListIndex)
        {
            string buildingNamespace =
                targetElement.NamespaceURI;

            string buildingPrefix =
                targetElement.Prefix;

            XmlElement boundedBy =
                document.CreateElement(
                    buildingPrefix,
                    "boundedBy",
                    buildingNamespace);

            XmlElement surfaceElement =
                document.CreateElement(
                    buildingPrefix,
                    GetSurfaceElementName(surface.SurfaceType),
                    buildingNamespace);

            WriteGmlId(
                surfaceElement,
                surface.GmlId);

            AppendGenericAttributes(
                document,
                surfaceElement,
                surface.Attributes);

            XmlElement multiSurfaceProperty =
                document.CreateElement(
                    buildingPrefix,
                    "lod2MultiSurface",
                    buildingNamespace);

            XmlElement multiSurface =
                document.CreateElement(
                    "gml",
                    "MultiSurface",
                    GmlNamespace);

            SurfaceGeometry geometry =
                surface.Geometry;

            if (geometry.GeometryType ==
                GeometryType.Polygon)
            {
                AppendPolygon(
                    document,
                    multiSurface,
                    part,
                    geometry.GmlId,
                    globalPosListIndex,
                    geometry.PosLists.Length);
            }
            else
            {
                AppendTriangulatedSurface(
                    document,
                    multiSurface,
                    part,
                    geometry.GmlId,
                    globalPosListIndex,
                    geometry.PosLists.Length);
            }

            multiSurfaceProperty.AppendChild(multiSurface);
            surfaceElement.AppendChild(multiSurfaceProperty);
            boundedBy.AppendChild(surfaceElement);

            return boundedBy;
        }

        private static void AppendPolygon(
            XmlDocument document,
            XmlElement multiSurface,
            BuildingPart part,
            string polygonId,
            int firstPosListIndex,
            int posListCount)
        {
            XmlElement surfaceMember =
                document.CreateElement(
                    "gml",
                    "surfaceMember",
                    GmlNamespace);

            XmlElement polygon =
                document.CreateElement(
                    "gml",
                    "Polygon",
                    GmlNamespace);

            WriteGmlId(
                polygon,
                polygonId);

            for (int i = 0; i < posListCount; i++)
            {
                int posListIndex =
                    firstPosListIndex + i;

                XmlElement ringContainer =
                    document.CreateElement(
                        "gml",
                        i == 0 ? "exterior" : "interior",
                        GmlNamespace);

                XmlElement linearRing =
                    CreateLinearRing(
                        document,
                        part,
                        posListIndex);

                ringContainer.AppendChild(linearRing);
                polygon.AppendChild(ringContainer);
            }

            surfaceMember.AppendChild(polygon);
            multiSurface.AppendChild(surfaceMember);
        }

        private static void AppendTriangulatedSurface(
    XmlDocument document,
    XmlElement multiSurface,
    BuildingPart part,
    string triangulatedSurfaceId,
    int firstPosListIndex,
    int triangleCount)
        {
            XmlElement surfaceMember =
                document.CreateElement(
                    "gml",
                    "surfaceMember",
                    GmlNamespace);

            XmlElement triangulatedSurface =
                document.CreateElement(
                    "gml",
                    "TriangulatedSurface",
                    GmlNamespace);

            WriteGmlId(
                triangulatedSurface,
                triangulatedSurfaceId);

            XmlElement trianglePatches =
                document.CreateElement(
                    "gml",
                    "trianglePatches",
                    GmlNamespace);

            for (int i = 0; i < triangleCount; i++)
            {
                XmlElement triangle =
                    document.CreateElement(
                        "gml",
                        "Triangle",
                        GmlNamespace);

                XmlElement exterior =
                    document.CreateElement(
                        "gml",
                        "exterior",
                        GmlNamespace);

                XmlElement linearRing =
                    CreateLinearRing(
                        document,
                        part,
                        firstPosListIndex + i);

                exterior.AppendChild(linearRing);
                triangle.AppendChild(exterior);
                trianglePatches.AppendChild(triangle);
            }

            triangulatedSurface.AppendChild(
                trianglePatches);

            surfaceMember.AppendChild(
                triangulatedSurface);

            multiSurface.AppendChild(
                surfaceMember);
        }

        private static XmlElement CreateLinearRing(
            XmlDocument document,
            BuildingPart part,
            int posListIndex)
        {
            if ((uint)posListIndex >=
                (uint)part.PosListPointIndices.Length - 1)
            {
                throw new InvalidDataException(
                    $"Ungültiger PosList-Index {posListIndex}.");
            }

            int start =
                part.PosListPointIndices[posListIndex];

            int end =
                part.PosListPointIndices[posListIndex + 1];

            if (start < 0 ||
                end < start ||
                end > part.Points.Length)
            {
                throw new InvalidDataException(
                    $"Ungültiger Punktbereich für PosList {posListIndex}.");
            }

            XmlElement linearRing =
                document.CreateElement(
                    "gml",
                    "LinearRing",
                    GmlNamespace);

            XmlElement posList =
                document.CreateElement(
                    "gml",
                    "posList",
                    GmlNamespace);

            posList.SetAttribute(
                "srsDimension",
                "3");

            posList.InnerText =
                CreatePosListValue(part, posListIndex);

            linearRing.AppendChild(posList);
            return linearRing;
        }

        private static string CreatePosListValue(
            BuildingPart part,
            int posListIndex)
        {
            if ((uint)posListIndex >=
                (uint)part.PosListPointIndices.Length - 1)
            {
                throw new InvalidDataException(
                    $"Ungültiger PosList-Index {posListIndex}.");
            }

            int start =
                part.PosListPointIndices[posListIndex];

            int end =
                part.PosListPointIndices[posListIndex + 1];

            if (start < 0 ||
                end < start ||
                end > part.Points.Length)
            {
                throw new InvalidDataException(
                    $"Ungültiger Punktbereich für PosList {posListIndex}.");
            }

            var values = new List<string>(
                Math.Max(0, end - start + 1) * 3);

            for (int pointIndex = start;
                 pointIndex < end;
                 pointIndex++)
            {
                Vector256<double> point =
                    part.Points.Span[pointIndex] +
                    part.Anchor;

                AppendPoint(values, point);
            }

            // Der Reader entfernt den doppelten Ringschlusspunkt.
            // Für GML wird er wieder ergänzt.
            if (end > start)
            {
                Vector256<double> firstPoint =
                    part.Points.Span[start] +
                    part.Anchor;

                AppendPoint(values, firstPoint);
            }

            return string.Join(" ", values);
        }

        private static void AppendPoint(
            List<string> values,
            Vector256<double> point)
        {
            values.Add(point[0].ToString(
                "R",
                CultureInfo.InvariantCulture));

            values.Add(point[1].ToString(
                "R",
                CultureInfo.InvariantCulture));

            values.Add(point[2].ToString(
                "R",
                CultureInfo.InvariantCulture));
        }

        private static string GetSurfaceElementName(
            SurfaceType surfaceType)
        {
            return surfaceType switch
            {
                SurfaceType.Ground => "GroundSurface",
                SurfaceType.Wall => "WallSurface",
                SurfaceType.Roof => "RoofSurface",
                _ => "ClosureSurface"
            };
        }

        private static void WriteGmlId(
            XmlElement element,
            string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return;

            element.SetAttribute(
                "id",
                GmlNamespace,
                id);
        }

        private static void AppendGenericAttributes(
            XmlDocument document,
            XmlElement target,
            Dictionary<string, string> attributes)
        {
            foreach ((string name, string value) in attributes)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                XmlElement stringAttribute =
                    document.CreateElement(
                        "gen",
                        "stringAttribute");

                stringAttribute.SetAttribute(
                    "name",
                    name);

                XmlElement attributeValue =
                    document.CreateElement(
                        "gen",
                        "value");

                attributeValue.InnerText = value;

                stringAttribute.AppendChild(attributeValue);
                target.AppendChild(stringAttribute);
            }
        }

        private static void RebuildLod2Solid(
            XmlElement targetElement)
        {
            XmlDocument document =
                targetElement.OwnerDocument
                ?? throw new InvalidOperationException(
                    "Das Ziel-Element besitzt kein OwnerDocument.");

            XmlElement? oldLod2Solid =
                targetElement.ChildNodes
                    .OfType<XmlElement>()
                    .FirstOrDefault(
                        static element =>
                            element.LocalName == "lod2Solid");

            XmlElement? oldSolid =
                oldLod2Solid?
                    .ChildNodes
                    .OfType<XmlElement>()
                    .FirstOrDefault(
                        static element =>
                            element.LocalName == "Solid");

            var geometryIds =
                new List<string>();

            foreach (XmlElement boundedBy in
                     targetElement.ChildNodes
                         .OfType<XmlElement>()
                         .Where(
                             static element =>
                                 element.LocalName == "boundedBy"))
            {
                XmlElement? surface =
                    boundedBy.ChildNodes
                        .OfType<XmlElement>()
                        .FirstOrDefault();

                if (surface is null)
                    continue;

                XmlElement? lod2MultiSurface =
                    surface.ChildNodes
                        .OfType<XmlElement>()
                        .FirstOrDefault(
                            static element =>
                                element.LocalName ==
                                "lod2MultiSurface");

                if (lod2MultiSurface is null)
                    continue;

                XmlElement? multiSurface =
                    lod2MultiSurface.ChildNodes
                        .OfType<XmlElement>()
                        .FirstOrDefault(
                            static element =>
                                element.LocalName ==
                                "MultiSurface");

                if (multiSurface is null)
                    continue;

                foreach (XmlElement surfaceMember in
                         multiSurface.ChildNodes
                             .OfType<XmlElement>()
                             .Where(
                                 static element =>
                                     element.LocalName ==
                                     "surfaceMember"))
                {
                    XmlElement? geometry =
                        surfaceMember.ChildNodes
                            .OfType<XmlElement>()
                            .FirstOrDefault();

                    if (geometry is null)
                        continue;

                    XmlAttribute? idAttribute =
                        GetAttributeByLocalName(
                            geometry,
                            "id");

                    if (idAttribute is null ||
                        string.IsNullOrWhiteSpace(
                            idAttribute.Value))
                    {
                        continue;
                    }

                    geometryIds.Add(idAttribute.Value);
                }
            }

            if (geometryIds.Count == 0)
            {
                if (oldLod2Solid is not null)
                {
                    targetElement.RemoveChild(oldLod2Solid);
                }

                return;
            }

            if (geometryIds.Count == 0)
                return;

            string buildingPrefix =
                targetElement.Prefix;

            string buildingNamespace =
                targetElement.NamespaceURI;

            XmlElement newLod2Solid =
                document.CreateElement(
                    buildingPrefix,
                    "lod2Solid",
                    buildingNamespace);

            XmlElement newSolid =
                document.CreateElement(
                    "gml",
                    "Solid",
                    GmlNamespace);

            // Vorhandene Solid-Attribute wie srsName
            // und srsDimension erhalten.
            if (oldSolid is not null)
            {
                foreach (XmlAttribute attribute
                         in oldSolid.Attributes)
                {
                    if (attribute.NamespaceURI.Length != 0)
                        continue;

                    newSolid.SetAttribute(
                        attribute.Name,
                        attribute.Value);
                }
            }

            XmlElement exterior =
                document.CreateElement(
                    "gml",
                    "exterior",
                    GmlNamespace);

            XmlElement compositeSurface =
                document.CreateElement(
                    "gml",
                    "CompositeSurface",
                    GmlNamespace);

            foreach (string geometryId in geometryIds)
            {
                XmlElement surfaceMember =
                    document.CreateElement(
                        "gml",
                        "surfaceMember",
                        GmlNamespace);

                XmlAttribute hrefAttribute =
                    document.CreateAttribute(
                        "xlink",
                        "href",
                        XLinkNamespace);

                hrefAttribute.Value =
                    $"#{geometryId}";

                surfaceMember.SetAttributeNode(
                    hrefAttribute);

                compositeSurface.AppendChild(
                    surfaceMember);
            }

            exterior.AppendChild(compositeSurface);
            newSolid.AppendChild(exterior);
            newLod2Solid.AppendChild(newSolid);
            if (oldLod2Solid is not null)
            {
                // Ersetzt den alten Knoten exakt an seiner bisherigen Position.
                targetElement.ReplaceChild(
                    newLod2Solid,
                    oldLod2Solid);
            }
            else
            {
                // Falls vorher kein lod2Solid vorhanden war:
                // wie bisher am Ende einfügen.
                targetElement.AppendChild(
                    newLod2Solid);
            }
        }
    }
}

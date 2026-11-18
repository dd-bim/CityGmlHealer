using System.Globalization;
using System.Runtime.Intrinsics;
using System.Xml;

using CityGmlElements.Elements;

namespace CityGmlElements;

public static partial class WriteCityGml
{
    /// <summary>
    /// Schreibt CityGML direkt in einen geöffneten XML-Stream.
    /// Es werden keine Buildings zwischengespeichert.
    /// </summary>
    private sealed class CityGmlWriter : IDisposable
    {
        private const string GmlNamespace =
            "http://www.opengis.net/gml";

        private const string CityGmlNamespace =
            "http://www.opengis.net/citygml/2.0";

        private const string BuildingNamespace =
            "http://www.opengis.net/citygml/building/2.0";

        private readonly System.Xml.XmlWriter _writer;

        private bool _completed;
        private bool _disposed;

        public CityGmlWriter(Stream output)
        {
            ArgumentNullException.ThrowIfNull(output);

            _writer = System.Xml.XmlWriter.Create(
                output,
                new XmlWriterSettings
                {
                    Indent = true,
                    Encoding = new System.Text.UTF8Encoding(false),
                    CloseOutput = false
                });

            _writer.WriteStartDocument();

            _writer.WriteStartElement(
                "core",
                "CityModel",
                CityGmlNamespace);

            _writer.WriteAttributeString(
                "xmlns",
                "gml",
                null,
                GmlNamespace);

            _writer.WriteAttributeString(
                "xmlns",
                "bldg",
                null,
                BuildingNamespace);
        }

        public void WriteBuilding(Building building)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_completed)
            {
                throw new InvalidOperationException(
                    "Der CityGML-Writer wurde bereits abgeschlossen.");
            }

            _writer.WriteStartElement(
                "core",
                "cityObjectMember",
                CityGmlNamespace);

            WriteBuildingElement(building);

            _writer.WriteEndElement();
        }

        public void Complete()
        {
            if (_completed)
                return;

            _writer.WriteEndElement(); // core:CityModel
            _writer.WriteEndDocument();
            _writer.Flush();

            _completed = true;
        }

        private void WriteBuildingElement(Building building)
        {
            _writer.WriteStartElement(
                "bldg",
                "Building",
                BuildingNamespace);

            WriteGmlId(building.GmlId);
            WriteAttributes(building.Attributes);

            foreach (BuildingPart part in building.BuildingParts)
                WriteBuildingPart(part);

            _writer.WriteEndElement();
        }

        private void WriteBuildingPart(BuildingPart part)
        {
            bool isBuildingPart =
                !string.IsNullOrWhiteSpace(part.PartGmlId);

            if (isBuildingPart)
            {
                _writer.WriteStartElement(
                    "bldg",
                    "consistsOfBuildingPart",
                    BuildingNamespace);

                _writer.WriteStartElement(
                    "bldg",
                    "BuildingPart",
                    BuildingNamespace);

                WriteGmlId(part.PartGmlId);
                WriteAttributes(part.Attributes);
            }

            WriteSurfaces(part);

            if (isBuildingPart)
            {
                _writer.WriteEndElement(); // bldg:BuildingPart
                _writer.WriteEndElement(); // bldg:consistsOfBuildingPart
            }
        }

        private void WriteSurfaces(BuildingPart part)
        {
            if (!part.HasValidLayout())
                return;

            int globalPosListIndex = 0;

            foreach (Surface surface in part.Surfaces)
            {
                SurfaceGeometry geometry = surface.Geometry;

                if (!geometry.Quality.IsValid)
                {
                    globalPosListIndex += geometry.PosLists.Length;
                    continue;
                }

                string surfaceElementName = surface.SurfaceType switch
                {
                    SurfaceType.Ground => "GroundSurface",
                    SurfaceType.Wall => "WallSurface",
                    SurfaceType.Roof => "RoofSurface",
                    _ => "ClosureSurface"
                };

                _writer.WriteStartElement(
                    "bldg",
                    "boundedBy",
                    BuildingNamespace);

                _writer.WriteStartElement(
                    "bldg",
                    surfaceElementName,
                    BuildingNamespace);

                WriteGmlId(surface.GmlId);
                WriteAttributes(surface.Attributes);

                _writer.WriteStartElement(
                    "bldg",
                    "lod2MultiSurface",
                    BuildingNamespace);

                _writer.WriteStartElement(
                    "gml",
                    "MultiSurface",
                    GmlNamespace);

                if (geometry.GeometryType == GeometryType.Polygon)
                {
                    WritePolygon(
                        part,
                        geometry.GmlId,
                        globalPosListIndex,
                        geometry.PosLists.Length);
                }
                else
                {
                    for (int i = 0; i < geometry.PosLists.Length; i++)
                    {
                        WritePolygon(
                            part,
                            $"{geometry.GmlId}_{i + 1}",
                            globalPosListIndex + i,
                            1);
                    }
                }

                _writer.WriteEndElement(); // gml:MultiSurface
                _writer.WriteEndElement(); // bldg:lod2MultiSurface
                _writer.WriteEndElement(); // Surface
                _writer.WriteEndElement(); // bldg:boundedBy

                globalPosListIndex += geometry.PosLists.Length;
            }
        }

        private void WritePolygon(
            BuildingPart part,
            string polygonId,
            int firstPosListIndex,
            int posListCount)
        {
            _writer.WriteStartElement(
                "gml",
                "surfaceMember",
                GmlNamespace);

            _writer.WriteStartElement(
                "gml",
                "Polygon",
                GmlNamespace);

            WriteGmlId(polygonId);

            for (int i = 0; i < posListCount; i++)
            {
                int posListIndex = firstPosListIndex + i;

                _writer.WriteStartElement(
                    "gml",
                    i == 0 ? "exterior" : "interior",
                    GmlNamespace);

                WriteLinearRing(part, posListIndex);

                _writer.WriteEndElement();
            }

            _writer.WriteEndElement(); // gml:Polygon
            _writer.WriteEndElement(); // gml:surfaceMember
        }

        private void WriteLinearRing(
            BuildingPart part,
            int posListIndex)
        {
            int start = part.PosListPointIndices[posListIndex];
            int end = part.PosListPointIndices[posListIndex + 1];

            _writer.WriteStartElement(
                "gml",
                "LinearRing",
                GmlNamespace);

            _writer.WriteStartElement(
                "gml",
                "posList",
                GmlNamespace);

            _writer.WriteAttributeString(
                "srsDimension",
                "3");

            for (int pointIndex = start; pointIndex < end; pointIndex++)
            {
                if (pointIndex > start)
                    _writer.WriteString(" ");

                Vector256<double> point =
                    part.Points.Span[pointIndex] + part.Anchor;

                WriteCoordinate(point[0]);
                _writer.WriteString(" ");

                WriteCoordinate(point[1]);
                _writer.WriteString(" ");

                WriteCoordinate(point[2]);
            }

            // Der Reader entfernt beim Einlesen den doppelten Schlusspunkt.
            // Für einen gültigen GML-Ring wird er wieder ergänzt.
            if (end > start)
            {
                Vector256<double> firstPoint =
                    part.Points.Span[start] + part.Anchor;

                _writer.WriteString(" ");

                WriteCoordinate(firstPoint[0]);
                _writer.WriteString(" ");

                WriteCoordinate(firstPoint[1]);
                _writer.WriteString(" ");

                WriteCoordinate(firstPoint[2]);
            }

            _writer.WriteEndElement(); // gml:posList
            _writer.WriteEndElement(); // gml:LinearRing
        }

        private void WriteCoordinate(double value)
        {
            _writer.WriteString(
                value.ToString(
                    "R",
                    CultureInfo.InvariantCulture));
        }

        private void WriteGmlId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return;

            _writer.WriteAttributeString(
                "gml",
                "id",
                GmlNamespace,
                id);
        }

        private void WriteAttributes(
            Dictionary<string, string> attributes)
        {
            foreach ((string name, string value) in attributes)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                _writer.WriteStartElement(
                    "gen",
                    "stringAttribute");

                _writer.WriteAttributeString(
                    "name",
                    name);

                _writer.WriteStartElement(
                    "gen",
                    "value");

                _writer.WriteString(value);

                _writer.WriteEndElement(); // gen:value
                _writer.WriteEndElement(); // gen:stringAttribute
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            if (!_completed)
                Complete();

            _writer.Dispose();
            _disposed = true;
        }
    }
}
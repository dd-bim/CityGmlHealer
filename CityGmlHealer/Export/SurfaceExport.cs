using CityGmlElements.Elements;
using CityGmlElements.Quality;

using CityGmlGeometry;

using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Export;

/// <summary>
/// Letzter Schritt: Dreiecke/Polygone direkt aus dem <see cref="SurfaceBlock"/> jeder Fläche in
/// <see cref="SolidMesh"/> exportieren -- kein Rehost, keine Neuprojektion, kein Fallback-Pfad (das
/// war beim Vorgängerprojekt erst nach mehreren Zwischenstufen erreicht, hier ist es die einzige Art,
/// wie Export funktioniert). Gruppiert nach <see cref="SurfaceBlock.ComponentId"/>: ein BuildingPart
/// kann in mehrere, sich höchstens an einzelnen Kanten berührende Solids zerfallen (Nutzer-Erkenntnis,
/// siehe <c>Healing.Stitching</c>-Typ-Doku) -- jede Komponente wird ein EIGENES Ausgabe-BuildingPart.
///
/// Normalerweise entsteht aus einem Block ein Randpolygon. Hat <see cref="CoordinateRepair"/> dessen
/// Ebenenzwang gelockert, werden dagegen alle realen CDT-Dreiecke als einzelne Polygone INNERHALB
/// derselben semantischen Surface ausgegeben. GML-ID, Typ und Attribute der Surface bleiben erhalten.
/// </summary>
public static class SurfaceExport
{
    /// <summary>
    /// Liefert bei Erfolg ein Element je Zusammenhangskomponente (Solid) in <paramref name="mesh"/>.
    /// Mehr als ein Ergebnis-Teil bekommt einen abgeleiteten <c>PartGmlId</c>-Suffix ("_solid1",
    /// "_solid2", ...), damit die Teile in der Datenbank eindeutig bleiben.
    /// </summary>
    public static bool TryCreateHealedBuildingParts(
        in Precision precision,
        BuildingPart original,
        SolidMesh mesh,
        out BuildingPart[] healedBuildingParts)
    {
        healedBuildingParts = [original];

        var byComponent = new SortedDictionary<int, List<SurfaceBlock>>();
        foreach (var block in mesh.Blocks)
        {
            // Leere Blöcke können nach späteren Mesh-Mutationen/Merges übrig bleiben und tragen
            // nichts zum Ergebnis bei.
            if (block.TriangleIndices.Count == 0)
                continue;
            if (!byComponent.TryGetValue(block.ComponentId, out var list))
                byComponent[block.ComponentId] = list = [];
            list.Add(block);
        }

        if (byComponent.Count == 0)
            return false;

        var results = new List<BuildingPart>(byComponent.Count);
        int solidNumber = 0;
        foreach (var blocks in byComponent.Values)
        {
            solidNumber++;
            string? partGmlId = byComponent.Count > 1
                ? (string.IsNullOrEmpty(original.PartGmlId) ? $"solid{solidNumber}" : $"{original.PartGmlId}_solid{solidNumber}")
                : original.PartGmlId;

            if (!TryBuildOnePart(in precision, mesh, original, blocks, partGmlId, out var part))
                return false;
            results.Add(part);
        }

        healedBuildingParts = [.. results];
        return true;
    }

    private static bool TryBuildOnePart(
        in Precision precision,
        SolidMesh mesh,
        BuildingPart original,
        List<SurfaceBlock> blocks,
        string? partGmlId,
        out BuildingPart part)
    {
        part = original;

        var surfaces = new List<Surface>(blocks.Count);
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
        var points = new List<Vector256<double>>();
        var surfacePolygonOffsets = new List<int> { 0 };
        var polygonRingOffsets = new List<int> { 0 };
        var ringPointOffsets = new List<int> { 0 };

        foreach (var block in blocks)
        {
            if (block.BoundaryRingStarts.Count == 0)
                return false; // nach Stitching + HoleClosing sollte jeder verbliebene Block mind. einen Randring haben

            var sourceSurface = block.SourceSurfaceIndex >= 0 && block.SourceSurfaceIndex < original.Surfaces.Length
                ? original.Surfaces[block.SourceSurfaceIndex]
                : null;
            string basePolygonId = sourceSurface?.Polygons.Length > 0
                ? sourceSurface.Polygons[0].GmlId
                : $"healed_{block.Index}";

            var polygons = new List<Polygon>();
            bool exportTriangles = block.ExportAsTriangles || block.ExteriorBoundaryRingStarts.Count != 1;
            if (exportTriangles)
            {
                int triangleNumber = 0;
                foreach (int triangle in block.TriangleIndices.Order())
                {
                    if (mesh.IsGhostTriangle(triangle))
                        continue;
                    int baseVertex = triangle * 3;
                    int aVertex = mesh.TriVerts[baseVertex];
                    int bVertex = mesh.TriVerts[baseVertex + 1];
                    int cVertex = mesh.TriVerts[baseVertex + 2];
                    var a = mesh.GetFinalPoint(block, aVertex);
                    var b = mesh.GetFinalPoint(block, bVertex);
                    var c = mesh.GetFinalPoint(block, cVertex);
                    var cross = (b - a).CrossProduct(c - a);
                    double signedDoubleArea = Vector256.Dot(cross, block.Plane.Normal);
                    if (!(signedDoubleArea > precision.DecimalsThresholdSquared))
                        return false;

                    AddPoint(a); AddPoint(b); AddPoint(c);
                    ringPointOffsets.Add(points.Count);
                    polygonRingOffsets.Add(ringPointOffsets.Count - 1);
                    triangleNumber++;
                    polygons.Add(new Polygon($"{basePolygonId}__triangle_{triangleNumber}",
                        QualityResult.Valid, [new LinearRing(QualityResult.Valid)]));
                }
                if (polygons.Count == 0)
                    return false;
            }
            else
            {
                var starts = new List<int>(1 + block.InteriorBoundaryRingStarts.Count)
                {
                    block.ExteriorBoundaryRingStarts[0]
                };
                starts.AddRange(block.InteriorBoundaryRingStarts);
                var rings = new LinearRing[starts.Count];
                for (int ringIndex = 0; ringIndex < starts.Count; ringIndex++)
                {
                    if (!Stitching.TryCollectFixedRing(mesh, block, starts[ringIndex], out var ringHalfEdges))
                        return false;
                    var ringPoints = new Vector256<double>[ringHalfEdges.Length];
                    var uniqueGridPoints = new HashSet<(double x, double y, double z)>();
                    for (int pointIndex = 0; pointIndex < ringHalfEdges.Length; pointIndex++)
                    {
                        var point = mesh.GetFinalPoint(block, mesh.OriginVertex(ringHalfEdges[pointIndex]));
                        ringPoints[pointIndex] = point;
                        if (!uniqueGridPoints.Add((point[0], point[1], point[2])))
                            return false; // Rundung darf keine zwei Ringvertices kollabieren lassen.
                    }
                    if (VectorExtensions.CalculatePolygonArea(ringPoints, block.Plane.Normal)
                        <= precision.DecimalsThresholdSquared)
                        return false;
                    foreach (var point in ringPoints)
                        AddPoint(point);
                    ringPointOffsets.Add(points.Count);
                    rings[ringIndex] = new LinearRing(QualityResult.Valid);
                }
                polygonRingOffsets.Add(ringPointOffsets.Count - 1);
                polygons.Add(new Polygon(basePolygonId, QualityResult.Valid, rings));
            }
            surfacePolygonOffsets.Add(polygonRingOffsets.Count - 1);

            surfaces.Add(new Surface(
                block.SurfaceType,
                sourceSurface?.GmlId ?? $"healed_{block.Index}",
                sourceSurface is null
                    ? []
                    : new Dictionary<string, string>(sourceSurface.Attributes, StringComparer.Ordinal),
                QualityResult.Valid,
                [.. polygons]));

            void AddPoint(Vector256<double> point)
            {
                points.Add(point);
                min = Vector256.Min(min, point);
                max = Vector256.Max(max, point);
            }
        }

        var repair = new RepairAction(QualityCodes.SurfacesChanged, RepairOutcome.Applied,
            QualityStage.Healing, new GeometryTarget(GeometryTargetKind.BuildingPart, partGmlId), [], []);
        part = original with
        {
            PartGmlId = partGmlId,
            Quality = new QualityResult(ValidationStatus.Valid, original.Quality.Issues, [.. original.Quality.Repairs, repair]),
            Anchor = mesh.Anchor,
            Min = min,
            Max = max,
            Points = [.. points],
            SurfacePolygonIndices = [.. surfacePolygonOffsets],
            PolygonRingIndices = [.. polygonRingOffsets],
            RingPointIndices = [.. ringPointOffsets],
            Surfaces = [.. surfaces],
        };
        return true;
    }
}

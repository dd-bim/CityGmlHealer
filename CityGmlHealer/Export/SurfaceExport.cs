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
/// Normalerweise entsteht aus jedem Außenring eines Blocks ein Polygon derselben semantischen
/// Surface; Innenringe werden geometrisch dem kleinsten umschließenden Außenring zugeordnet. Hat
/// <see cref="CoordinateRepair"/> den Ebenenzwang gelockert, werden dagegen alle realen
/// CDT-Dreiecke als einzelne Polygone INNERHALB derselben Surface ausgegeben. GML-ID, Typ und
/// Attribute der überlebenden Surface bleiben erhalten.
/// </summary>
public static class SurfaceExport
{
    private sealed record ExportRing(Vector256<double>[] Points, Vector128<double>[] LocalPoints,
        double Area);

    internal readonly record struct SurfaceExportFailure(
        string Reason, int Block = -1, int Triangle = -1, int Ring = -1);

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
        => TryCreateHealedBuildingParts(
            in precision, original, mesh, out healedBuildingParts, out _);

    internal static bool TryCreateHealedBuildingParts(
        in Precision precision,
        BuildingPart original,
        SolidMesh mesh,
        out BuildingPart[] healedBuildingParts,
        out SurfaceExportFailure failure)
    {
        healedBuildingParts = [original];
        failure = default;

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
        {
            failure = new("mesh-has-no-components");
            return false;
        }

        var results = new List<BuildingPart>(byComponent.Count);
        int solidNumber = 0;
        foreach (var blocks in byComponent.Values)
        {
            solidNumber++;
            string? partGmlId = byComponent.Count > 1
                ? (string.IsNullOrEmpty(original.PartGmlId) ? $"solid{solidNumber}" : $"{original.PartGmlId}_solid{solidNumber}")
                : original.PartGmlId;

            if (!TryBuildOnePart(
                in precision, mesh, original, blocks, partGmlId, out var part, out failure))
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
        out BuildingPart part,
        out SurfaceExportFailure failure)
    {
        part = original;
        failure = default;

        var surfaces = new List<Surface>(blocks.Count);
        var surfaceSourceIndices = new List<int>(blocks.Count);
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
        var points = new List<Vector256<double>>();
        var surfacePolygonOffsets = new List<int> { 0 };
        var polygonRingOffsets = new List<int> { 0 };
        var ringPointOffsets = new List<int> { 0 };

        foreach (var block in blocks)
        {
            if (block.BoundaryRingStarts.Count == 0)
            {
                failure = new("block-has-no-boundary", block.Index);
                return false; // nach Stitching + HoleClosing sollte jeder verbliebene Block mind. einen Randring haben
            }

            var sourceSurface = block.SourceSurfaceIndex >= 0 && block.SourceSurfaceIndex < original.Surfaces.Length
                ? original.Surfaces[block.SourceSurfaceIndex]
                : null;
            string basePolygonId = sourceSurface?.Polygons.Length > 0
                ? sourceSurface.Polygons[0].GmlId
                : $"healed_{block.Index}";

            var polygons = new List<Polygon>();
            bool exportTriangles = block.ExportAsTriangles;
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
                    double doubleAreaSquared = Vector256.Dot(cross, cross);
                    if (!(doubleAreaSquared
                        > precision.DecimalsThresholdSquared * precision.DecimalsThresholdSquared))
                    {
                        failure = new("rounded-triangle-collapsed", block.Index, triangle);
                        return false;
                    }
                    double signedDoubleArea = Vector256.Dot(cross, block.Plane.Normal);
                    if (signedDoubleArea < 0)
                    {
                        (b, c) = (c, b);
                    }

                    AddPoint(a); AddPoint(b); AddPoint(c);
                    ringPointOffsets.Add(points.Count);
                    polygonRingOffsets.Add(ringPointOffsets.Count - 1);
                    triangleNumber++;
                    polygons.Add(new Polygon($"{basePolygonId}__triangle_{triangleNumber}",
                        QualityResult.Valid, [new LinearRing(QualityResult.Valid)]));
                }
                if (polygons.Count == 0)
                {
                    failure = new("block-has-no-real-triangles", block.Index);
                    return false;
                }
            }
            else
            {
                var exteriors = new ExportRing[block.ExteriorBoundaryRingStarts.Count];
                for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
                {
                    if (!TryCollectExportRing(in precision, mesh, block,
                        block.ExteriorBoundaryRingStarts[exteriorIndex], out exteriors[exteriorIndex],
                        out string ringFailure))
                    {
                        failure = new(ringFailure, block.Index,
                            Ring: block.ExteriorBoundaryRingStarts[exteriorIndex]);
                        return false;
                    }
                }

                var holesByExterior = new List<ExportRing>[exteriors.Length];
                for (int i = 0; i < holesByExterior.Length; i++) holesByExterior[i] = [];
                foreach (int start in block.InteriorBoundaryRingStarts)
                {
                    if (!TryCollectExportRing(
                        in precision, mesh, block, start, out var hole, out string ringFailure))
                    {
                        failure = new(ringFailure, block.Index, Ring: start);
                        return false;
                    }
                    int owner = FindSmallestContainingExterior(exteriors, hole.LocalPoints[0]);
                    if (owner < 0)
                    {
                        failure = new("interior-ring-without-exterior", block.Index, Ring: start);
                        return false;
                    }
                    holesByExterior[owner].Add(hole);
                }

                for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
                {
                    var exterior = exteriors[exteriorIndex];
                    var holes = holesByExterior[exteriorIndex];
                    var rings = new LinearRing[1 + holes.Count];
                    AddRing(exterior, 0);
                    for (int holeIndex = 0; holeIndex < holes.Count; holeIndex++)
                        AddRing(holes[holeIndex], holeIndex + 1);
                    polygonRingOffsets.Add(ringPointOffsets.Count - 1);
                    string polygonId = exteriors.Length == 1
                        ? basePolygonId
                        : $"{basePolygonId}__polygon_{exteriorIndex + 1}";
                    polygons.Add(new Polygon(polygonId, QualityResult.Valid, rings));

                    void AddRing(ExportRing ring, int ringIndex)
                    {
                        foreach (var point in ring.Points)
                            AddPoint(point);
                        ringPointOffsets.Add(points.Count);
                        rings[ringIndex] = new LinearRing(QualityResult.Valid);
                    }
                }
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
            surfaceSourceIndices.Add(block.SourceSurfaceIndex);

            void AddPoint(Vector256<double> point)
            {
                points.Add(point);
                min = Vector256.Min(min, point);
                max = Vector256.Max(max, point);
            }
        }

        // Getrennte Winding-Komponenten benötigen intern unabhängige Blocks für Stitching-
        // ComponentId und Flip-Parität. Innerhalb desselben Ausgabe-Solids bleiben sie semantisch
        // jedoch EINE CityGML-Surface mit mehreren Polygonen.
        if (surfaces.Count > 1)
        {
            var combined = new List<Surface>(surfaces.Count);
            var combinedSources = new List<int>(surfaces.Count);
            for (int i = 0; i < surfaces.Count; i++)
            {
                int source = surfaceSourceIndices[i];
                if (source >= 0 && combined.Count > 0 && combinedSources[^1] == source)
                {
                    var previous = combined[^1];
                    combined[^1] = previous with
                    {
                        Polygons = [.. previous.Polygons, .. surfaces[i].Polygons],
                    };
                }
                else
                {
                    combined.Add(surfaces[i]);
                    combinedSources.Add(source);
                }
            }
            surfaces = combined;

            // Sobald eine Surface mehrere Polygone besitzt, bekommen alle eine stabile eindeutige
            // Ableitung der ursprünglichen Basis-ID.
            foreach (var surface in surfaces)
            {
                if (surface.Polygons.Length <= 1)
                    continue;
                string baseId = surface.Polygons[0].GmlId;
                int marker = baseId.IndexOf("__polygon_", StringComparison.Ordinal);
                if (marker >= 0) baseId = baseId[..marker];
                for (int polygonIndex = 0; polygonIndex < surface.Polygons.Length; polygonIndex++)
                    surface.Polygons[polygonIndex] = surface.Polygons[polygonIndex] with
                    {
                        GmlId = $"{baseId}__polygon_{polygonIndex + 1}",
                    };
            }
        }

        surfacePolygonOffsets.Clear();
        surfacePolygonOffsets.Add(0);
        int polygonOffset = 0;
        foreach (var surface in surfaces)
        {
            polygonOffset += surface.Polygons.Length;
            surfacePolygonOffsets.Add(polygonOffset);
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

    private static bool TryCollectExportRing(
        in Precision precision,
        SolidMesh mesh,
        SurfaceBlock block,
        int start,
        out ExportRing ring,
        out string failure)
    {
        ring = null!;
        failure = string.Empty;
        if (!Stitching.TryCollectFixedRing(mesh, block, start, out var halfEdges))
        {
            failure = "fixed-ring-invalid";
            return false;
        }

        var points = new Vector256<double>[halfEdges.Length];
        var localPoints = new Vector128<double>[halfEdges.Length];
        var uniqueGridPoints = new HashSet<(double x, double y, double z)>();
        for (int pointIndex = 0; pointIndex < halfEdges.Length; pointIndex++)
        {
            var point = mesh.GetFinalPoint(block, mesh.OriginVertex(halfEdges[pointIndex]));
            points[pointIndex] = point;
            localPoints[pointIndex] = block.Plane.ProjectToLocal(point);
            if (!uniqueGridPoints.Add((point[0], point[1], point[2])))
            {
                failure = "rounded-ring-vertex-collision";
                return false; // Rundung darf keine zwei Ringvertices kollabieren lassen.
            }
        }

        double area = VectorExtensions.CalculatePolygonArea(points, block.Plane.Normal);
        if (area <= precision.DecimalsThresholdSquared)
        {
            failure = "rounded-ring-area-collapsed";
            return false;
        }
        ring = new ExportRing(points, localPoints, area);
        return true;
    }

    private static int FindSmallestContainingExterior(ExportRing[] exteriors, Vector128<double> point)
    {
        int owner = -1;
        double ownerArea = double.MaxValue;
        for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
        {
            var exterior = exteriors[exteriorIndex];
            if (exterior.Area >= ownerArea || !PointInRing(exterior.LocalPoints, point))
                continue;
            owner = exteriorIndex;
            ownerArea = exterior.Area;
        }
        return owner;
    }

    private static bool PointInRing(Vector128<double>[] ring, Vector128<double> point)
    {
        bool inside = false;
        var a = ring[^1];
        foreach (var b in ring)
        {
            if ((a[1] > point[1]) != (b[1] > point[1])
                && point[0] < ((b[0] - a[0]) * (point[1] - a[1]) / (b[1] - a[1])) + a[0])
                inside = !inside;
            a = b;
        }
        return inside;
    }
}

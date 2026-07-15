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
/// Ein <see cref="Polygon"/> braucht nur seine RANDRINGE (<see cref="LinearRing"/>), keine
/// Dreiecksdaten -- deshalb genügt hier der Randlauf über <see cref="SurfaceBlock.BoundaryRingStarts"/>
/// (<see cref="Stitching.TryCollectFixedRing"/>), OHNE Innen-/Außen-Klassifikation der Dreiecke per
/// Winding Number. Diese Klassifikation wäre nur für eine echte Dreiecks-Vermaschung (z. B. OBJ-Export
/// mit korrekt ausgeschnittenen Löchern) nötig -- siehe <see cref="SolidMesh.WriteObj"/>, das diesen
/// einen bekannten Schönheitsfehler (Lochinneres wird mangels Klassifikation mit exportiert) bewusst in
/// Kauf nimmt, da echte Polygonlöcher in LOD2-Daten praktisch nicht vorkommen.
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
            // Leere Bloecke (z. B. ein von OverlapResolution als Loch in einen Host hineingestanzter
            // und geloeschter Gast) tragen nichts zum Ergebnis bei.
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

            if (!TryBuildOnePart(mesh, original, blocks, partGmlId, out var part))
                return false;
            results.Add(part);
        }

        healedBuildingParts = [.. results];
        return true;
    }

    private static bool TryBuildOnePart(
        SolidMesh mesh,
        BuildingPart original,
        List<SurfaceBlock> blocks,
        string? partGmlId,
        out BuildingPart part)
    {
        part = original;

        var surfaces = new Surface[blocks.Count];
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
        var points = new List<Vector256<double>>();
        var surfacePolygonOffsets = new List<int> { 0 };
        var polygonRingOffsets = new List<int> { 0 };
        var ringPointOffsets = new List<int> { 0 };

        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.BoundaryRingStarts.Count == 0)
                return false; // nach Stitching + HoleClosing sollte jeder verbliebene Block mind. einen Randring haben

            var rings = new LinearRing[block.BoundaryRingStarts.Count];
            for (int r = 0; r < block.BoundaryRingStarts.Count; r++)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, block.BoundaryRingStarts[r], out var ringHalfEdges))
                    return false;

                for (int k = 0; k < ringHalfEdges.Length; k++)
                {
                    // mesh.Points ist ANKER-RELATIV (siehe SolidMesh.Anchor-Doku) -- hier einzige
                    // Stelle im Export, an der wieder auf absolute Koordinaten zurueckgerechnet wird.
                    var p = mesh.Points[mesh.OriginVertex(ringHalfEdges[k])] + mesh.Anchor;
                    points.Add(p);
                    min = Vector256.Min(min, p);
                    max = Vector256.Max(max, p);
                }
                ringPointOffsets.Add(points.Count);
                rings[r] = new LinearRing(QualityResult.Valid);
            }
            polygonRingOffsets.Add(ringPointOffsets.Count - 1);
            surfacePolygonOffsets.Add(polygonRingOffsets.Count - 1);

            var sourceSurface = block.SourceSurfaceIndex >= 0 && block.SourceSurfaceIndex < original.Surfaces.Length
                ? original.Surfaces[block.SourceSurfaceIndex]
                : null;

            var polygonGmlId = sourceSurface?.Polygons.Length > 0
                ? sourceSurface.Polygons[0].GmlId
                : $"healed_{block.Index}";

            var polygon = new Polygon(polygonGmlId, QualityResult.Valid, rings);

            surfaces[i] = new Surface(
                block.SurfaceType,
                sourceSurface?.GmlId ?? $"healed_{block.Index}",
                sourceSurface?.Attributes ?? [],
                QualityResult.Valid,
                [polygon]);
        }

        var repair = new RepairAction(QualityCodes.SurfacesChanged, RepairOutcome.Applied,
            QualityStage.Healing, new GeometryTarget(GeometryTargetKind.BuildingPart, partGmlId), [], []);
        part = original with
        {
            PartGmlId = partGmlId,
            Quality = new QualityResult(ValidationStatus.Valid, original.Quality.Issues, [.. original.Quality.Repairs, repair]),
            Min = min,
            Max = max,
            Points = [.. points],
            SurfacePolygonIndices = [.. surfacePolygonOffsets],
            PolygonRingIndices = [.. polygonRingOffsets],
            RingPointIndices = [.. ringPointOffsets],
            Surfaces = surfaces,
        };
        return true;
    }
}

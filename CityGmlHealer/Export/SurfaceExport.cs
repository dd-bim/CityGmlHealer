using CityGmlElements.Elements;
using CityGmlElements.Quality;

using CityGmlGeometry;

using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using System.Globalization;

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
/// Solid-Validierungs-Invariante 4 (CLAUDE.md): jede Ausgabe-Surface enthält genau EINE zusammen-
/// hängende Komponente -- entweder ein Polygon (ein Außenring + ggf. Löcher desselben Blocks) oder ein
/// TriangulatedSurface (alle realen CDT-Dreiecke EINES Blocks als kompakte Ringliste ohne Loch-
/// Hierarchie, NICHT als einzelne Polygone -- das spart bei gelockerten, nicht mehr planaren Surfaces
/// massiv Ausgabegröße). Erzeugt ein Block mehrere unabhängige Außenringe (mehrere getrennte Ränder
/// EINES Winding-Blocks) oder erzeugt eine Ursprungs-Surface mehrere unabhängige Blöcke im selben
/// Solid, wird jede Komponente eine EIGENE Surface: die erste behält GmlId/Typ/Attribute der Ursprungs-
/// Surface, weitere bekommen eine neu erzeugte GmlId (siehe <see cref="ResolveComponentIdentity"/>)
/// und denselben Typ (Attribute gehören nur der ersten Komponente).
/// </summary>
public static class SurfaceExport
{
    /// <summary><c>Local2D</c> ist eine exakte 2D-Projektion der (bereits <c>CoordinateRepair</c>-
    /// gerundeten) Rasterpunkte: die dominante Achse der Block-Ebene wird fallen gelassen (dieselbe
    /// Technik wie beim Ohrabschneiden in <see cref="Export.SolidValidation"/>), keine Projektion auf
    /// die -- im Allgemeinen nicht rasterexakte -- gefittete lokale Ebenenbasis mehr.</summary>
    private sealed record ExportRing(Vector256<double>[] Points, (long U, long V)[] Local2D,
        double Area);

    internal readonly record struct SurfaceExportFailure(
        HealingFailureReason Reason, int Block = -1, int Triangle = -1, int Ring = -1);

    /// <summary>
    /// Liefert bei Erfolg ein Element je Zusammenhangskomponente (Solid) in <paramref name="mesh"/>
    /// -- über ALLE BuildingParts von <paramref name="building"/> hinweg (Building-weite Heilung). Ein
    /// Ausgabe-Teil, der 1:1 unverändert einem einzigen Original-BuildingPart entspricht (kein Party-
    /// Wall-Merge mehrerer Teile, keine Aufspaltung des Original-Teils in mehrere Solids), behält
    /// dessen <c>PartGmlId</c> unverändert (Nutzer-Vorgabe: alte IDs bleiben). Jeder andere, durch die
    /// Heilung tatsächlich NEU entstandene Ausgabe-Teil bekommt <c>{Building.GmlId}_{PartIndex}_Part</c>
    /// (0-basierter Ausgabe-Index) -- ein eigenes, von der Building-Id abgeleitetes Schema statt eines
    /// bloßen Suffixes auf einer möglicherweise wiederverwendeten Original-Id, siehe CLAUDE.md.
    /// </summary>
    public static bool TryCreateHealedBuildingParts(
        in Precision precision,
        Building building,
        SolidMesh mesh,
        out BuildingPart[] healedBuildingParts)
        => TryCreateHealedBuildingParts(
            in precision, building, mesh, out healedBuildingParts, out _);

    internal static bool TryCreateHealedBuildingParts(
        in Precision precision,
        Building building,
        SolidMesh mesh,
        out BuildingPart[] healedBuildingParts,
        out SurfaceExportFailure failure,
        HealingLog? log = null)
    {
        healedBuildingParts = building.BuildingParts;
        failure = default;
        var surfaceOffsets = building.BuildingPartSurfaceOffsets();
        var mergedAbsorbed = ResolveMergedAbsorbed(building, surfaceOffsets, log);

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
            failure = new(HealingFailureReason.MeshHasNoComponents);
            return false;
        }

        // Erste Runde: pro Solid Basis-Teil und Mehr-Teile-Zugehörigkeit bestimmen -- noetig, um zu
        // entscheiden, ob ein Ausgabe-Teil ein unveraenderter 1:1-Nachfolger EINES Original-
        // BuildingParts ist (dessen Original-Id bleibt, Nutzer-Vorgabe: alte Ids bleiben) oder ein
        // durch die Heilung NEU entstandenes Ergebnis ist (Party-Wall-Verschmelzung mehrerer Teile,
        // ODER Aufspaltung EINES Teils in mehrere Solids -- dann beansprucht keines der Ergebnisse
        // mehr exklusiv die Original-Id, siehe <see cref="ResolveComponentIdentity"/> fuer das Schema
        // neu erzeugter Elemente).
        var componentBlocks = new List<List<SurfaceBlock>>(byComponent.Values);
        var primaryPartIndices = new int[componentBlocks.Count];
        var spansMultipleParts = new bool[componentBlocks.Count];
        for (int i = 0; i < componentBlocks.Count; i++)
        {
            primaryPartIndices[i] = ResolvePrimaryPartIndex(surfaceOffsets, componentBlocks[i]);
            spansMultipleParts[i] = BlocksSpanMultipleParts(
                surfaceOffsets, componentBlocks[i], primaryPartIndices[i]);
        }
        var exclusiveSolidCountPerPart = new Dictionary<int, int>();
        for (int i = 0; i < componentBlocks.Count; i++)
        {
            if (spansMultipleParts[i]) continue;
            exclusiveSolidCountPerPart.TryGetValue(primaryPartIndices[i], out int count);
            exclusiveSolidCountPerPart[primaryPartIndices[i]] = count + 1;
        }

        var results = new List<BuildingPart>(componentBlocks.Count);
        for (int i = 0; i < componentBlocks.Count; i++)
        {
            var blocks = componentBlocks[i];
            var primaryPart = building.BuildingParts[primaryPartIndices[i]];
            bool isNewPart = spansMultipleParts[i] || exclusiveSolidCountPerPart[primaryPartIndices[i]] > 1;
            string? partGmlId = isNewPart ? $"{building.GmlId}_{i}_Part" : primaryPart.PartGmlId;

            if (!TryBuildOnePart(
                in precision, mesh, building, surfaceOffsets, primaryPart, blocks, partGmlId, i,
                mergedAbsorbed, out var part, out failure))
                return false;
            results.Add(part);
        }

        healedBuildingParts = [.. results];
        return true;
    }

    /// <summary>Kleinster Teil-Index unter allen Blöcken einer Solid-Komponente, deren
    /// <see cref="SurfaceBlock.SourceSurfaceIndex"/> auf eine echte Ursprungs-Surface verweist
    /// (synthetische Lochflächen mit -1 werden ignoriert). Dient als "Basis"-BuildingPart, von dem
    /// Attribute/Quality/BuildingGmlId für den `with`-Ausdruck übernommen werden.</summary>
    private static int ResolvePrimaryPartIndex(int[] surfaceOffsets, List<SurfaceBlock> blocks)
    {
        int best = int.MaxValue;
        foreach (var block in blocks)
        {
            if (block.SourceSurfaceIndex < 0) continue;
            if (Building.TryResolveSurface(surfaceOffsets, block.SourceSurfaceIndex, out int partIndex, out _))
                best = Math.Min(best, partIndex);
        }
        return best == int.MaxValue ? 0 : best;
    }

    private static bool BlocksSpanMultipleParts(int[] surfaceOffsets, List<SurfaceBlock> blocks, int primaryPartIndex)
    {
        foreach (var block in blocks)
        {
            if (block.SourceSurfaceIndex < 0) continue;
            if (Building.TryResolveSurface(surfaceOffsets, block.SourceSurfaceIndex, out int partIndex, out _)
                && partIndex != primaryPartIndex)
                return true;
        }
        return false;
    }

    private static Surface? ResolveSourceSurface(Building building, int[] surfaceOffsets, int globalSurfaceIndex)
    {
        if (globalSurfaceIndex < 0)
            return null;
        if (!Building.TryResolveSurface(surfaceOffsets, globalSurfaceIndex, out int partIndex, out int localIndex))
            return null;
        var surfaces = building.BuildingParts[partIndex].Surfaces;
        return (uint)localIndex < (uint)surfaces.Length ? surfaces[localIndex] : null;
    }

    /// <summary>
    /// Löst die Merge-Ereignisse des <see cref="HealingLog"/>s in eine Abbildung
    /// "überlebender Quellflächen-Index → kommagetrennte GmlIds der aufgegangenen Flächen" auf --
    /// TRANSITIV über Kettenmerges (ging A in B auf und B danach in C, werden A und B beide C
    /// zugeschrieben, da nur C den Export erreicht). Synthetische Lochflächen erscheinen als
    /// "synthetic-hole".
    /// </summary>
    private static Dictionary<int, string>? ResolveMergedAbsorbed(
        Building building, int[] surfaceOffsets, HealingLog? log)
    {
        if (log is not { SurfaceMerges.Count: > 0 })
            return null;

        var absorbedInto = new Dictionary<int, int>();
        foreach (var (survivor, absorbed) in log.SurfaceMerges)
            if (absorbed >= 0)
                absorbedInto[absorbed] = survivor;

        var namesBySurvivor = new Dictionary<int, List<string>>();
        foreach (var (survivor, absorbed) in log.SurfaceMerges)
        {
            int finalSurvivor = survivor;
            while (absorbedInto.TryGetValue(finalSurvivor, out int next))
                finalSurvivor = next;
            string name = absorbed < 0
                ? "synthetic-hole"
                : ResolveSourceSurface(building, surfaceOffsets, absorbed)?.GmlId
                    ?? $"surface#{absorbed.ToString(CultureInfo.InvariantCulture)}";
            if (!namesBySurvivor.TryGetValue(finalSurvivor, out var names))
                namesBySurvivor[finalSurvivor] = names = [];
            names.Add(name);
        }
        var joined = new Dictionary<int, string>(namesBySurvivor.Count);
        foreach (var (survivor, names) in namesBySurvivor)
            joined[survivor] = string.Join(",", names);
        return joined;
    }

    private static bool TryBuildOnePart(
        in Precision precision,
        SolidMesh mesh,
        Building building,
        int[] surfaceOffsets,
        BuildingPart primaryPart,
        List<SurfaceBlock> blocks,
        string? partGmlId,
        int outputPartIndex,
        Dictionary<int, string>? mergedAbsorbed,
        out BuildingPart part,
        out SurfaceExportFailure failure)
    {
        part = primaryPart;
        failure = default;

        var surfaces = new List<Surface>(blocks.Count);
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);
        var points = new List<Vector256<double>>();
        var ringPointOffsets = new List<int> { 0 };
        // Zaehlt bereits exportierte Komponenten je Ursprungs-Surface (Invariante 4: erste Komponente
        // behaelt Id/Attribute, weitere bekommen eine abgeleitete "__component_n"-Id). Zaehlt sowohl
        // ueber mehrere Bloecke derselben Ursprungs-Surface als auch ueber mehrere unabhaengige
        // Aussenringe INNERHALB eines Blocks. Der Schluessel ist der GLOBALE SourceSurfaceIndex, bleibt
        // also auch ueber mehrere BuildingParts hinweg eindeutig.
        var componentCounters = new Dictionary<int, int>();

        foreach (var block in blocks)
        {
            if (block.BoundaryRingStarts.Count == 0)
            {
                failure = new(HealingFailureReason.BlockHasNoBoundary, block.Index);
                return false; // nach Stitching + HoleClosing sollte jeder verbliebene Block mind. einen Randring haben
            }

            var sourceSurface = ResolveSourceSurface(building, surfaceOffsets, block.SourceSurfaceIndex);

            // Policy H/V/G: Wall (Vertical) und Ground (Horizontal) immer als ein Polygon —
            // nie TIN, nie fragmentierte Dreieckspolygone. TIN nur fuer gelockerte Roof/None.
            if (block.ExportAsTriangles
                && (block.SurfaceType == SurfaceType.Wall || block.SurfaceType == SurfaceType.Ground))
            {
                failure = new(HealingFailureReason.StructuralSurfaceMustRemainPolygon, block.Index);
                return false;
            }

            bool added = block.ExportAsTriangles
                ? TryAddTriangulatedSurface(in precision, mesh, block, sourceSurface, componentCounters,
                    building.GmlId, outputPartIndex, mergedAbsorbed, surfaces, points, ringPointOffsets,
                    ref min, ref max, out failure)
                : TryAddPolygonSurfaces(in precision, mesh, block, sourceSurface, componentCounters,
                    building.GmlId, outputPartIndex, mergedAbsorbed, surfaces, points, ringPointOffsets,
                    ref min, ref max, out failure);
            if (!added)
                return false;
        }

        var surfacePosListOffsets = new List<int>(surfaces.Count + 1) { 0 };
        int posListOffset = 0;
        foreach (var surface in surfaces)
        {
            posListOffset += surface.Geometry.PosLists.Length;
            surfacePosListOffsets.Add(posListOffset);
        }

        var repair = new RepairAction(QualityCodes.SurfacesChanged, RepairOutcome.Applied,
            QualityStage.Healing, new GeometryTarget(GeometryTargetKind.BuildingPart, partGmlId), [], []);
        part = primaryPart with
        {
            PartGmlId = partGmlId,
            Quality = new QualityResult(ValidationStatus.Valid, primaryPart.Quality.Issues, [.. primaryPart.Quality.Repairs, repair]),
            Anchor = mesh.Anchor,
            Min = min,
            Max = max,
            Points = points.ToArray(),
            SurfacePosListIndices = [.. surfacePosListOffsets],
            PosListPointIndices = [.. ringPointOffsets],
            Surfaces = [.. surfaces],
        };
        return true;
    }

    /// <summary>
    /// Gelockerte Roof/None-Surfaces (<see cref="SurfaceBlock.ExportAsTriangles"/>): alle realen
    /// CDT-Dreiecke EINES Blocks als EIN <see cref="GeometryType.TriangulatedSurface"/>.
    /// Wall/Ground duerfen diesen Pfad nicht erreichen (strukturelle H/V-Flaechen).
    /// </summary>
    private static bool TryAddTriangulatedSurface(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, Surface? sourceSurface,
        Dictionary<int, int> componentCounters, string buildingGmlId, int outputPartIndex,
        Dictionary<int, string>? mergedAbsorbed,
        List<Surface> surfaces, List<Vector256<double>> points,
        List<int> ringPointOffsets, ref Vector256<double> min, ref Vector256<double> max,
        out SurfaceExportFailure failure)
    {
        failure = default;
        var posLists = new List<PosList>();
        foreach (var triangle in block.TriangleIndices.OrderBy(static t => t.Value))
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            var aVertex = new VertexId(mesh.TriVerts[triangle.Edge(0)]);
            var bVertex = new VertexId(mesh.TriVerts[triangle.Edge(1)]);
            var cVertex = new VertexId(mesh.TriVerts[triangle.Edge(2)]);
            var a = mesh.GetFinalPoint(block, aVertex);
            var b = mesh.GetFinalPoint(block, bVertex);
            var c = mesh.GetFinalPoint(block, cVertex);
            var cross = (b - a).CrossProduct(c - a);
            double doubleAreaSquared = Vector256.Dot(cross, cross);
            if (!(doubleAreaSquared
                > precision.DecimalsThresholdSquared * precision.DecimalsThresholdSquared))
            {
                failure = new(HealingFailureReason.RoundedTriangleCollapsed, block.Index, triangle);
                return false;
            }
            // KEINE Neuausrichtung gegen block.Plane.Normal: Stitching/FlipBlockWinding haben die
            // Windung bereits fuer den GESAMTEN Block konsistent nach aussen orientiert, bevor der
            // Export ueberhaupt laeuft (mesh.TriVerts-Reihenfolge ist bereits verbindlich). Eine
            // pro-Dreieck unabhaengige Vorzeichenpruefung gegen die EINE gemittelte Blockebene ist bei
            // einem gelockerten, nicht mehr planaren Block unzuverlaessig -- steht die lokale
            // Dreiecksnormale nahezu senkrecht zur gemittelten Blocknormale (z. B. eine kleine
            // Giebelspitze auf einer sonst vertikalen Wand), kippt das Vorzeichen durch numerisches
            // Rauschen und flippt EIN Dreieck eines eigentlich schon korrekt zueinander gewickelten
            // Nachbarpaares -- genau das erzeugte den Orientierungswiderspruch, den SolidValidation an
            // `DESNALK0pF001g4s` fand (verifiziert: ohne Flip stimmt die gemeinsame Kante der beiden
            // Dreiecke bereits gegenlaeufig). Der Polygon-Exportpfad (`TryCollectExportRing`) hat dieses
            // Problem nie gehabt, da er die Ringreihenfolge direkt aus der Mesh-Randkette uebernimmt.

            // Kein nested lokales AddPoint: local functions duerfen die ref-Parameter min/max des
            // umschliessenden Methodenkopfs nicht erfassen (CS1628) -- daher direkt inline.
            points.Add(a); min = Vector256.Min(min, a); max = Vector256.Max(max, a);
            points.Add(b); min = Vector256.Min(min, b); max = Vector256.Max(max, b);
            points.Add(c); min = Vector256.Min(min, c); max = Vector256.Max(max, c);
            ringPointOffsets.Add(points.Count);
            posLists.Add(new PosList(QualityResult.Valid));
        }
        if (posLists.Count == 0)
        {
            failure = new(HealingFailureReason.BlockHasNoRealTriangles, block.Index);
            return false;
        }

        ResolveComponentIdentity(buildingGmlId, outputPartIndex, surfaces.Count, block, sourceSurface,
            componentCounters, triangulated: true, mergedAbsorbed,
            out string surfaceGmlId, out string geometryGmlId,
            out var attributes, out var quality);
        surfaces.Add(new Surface(block.SurfaceType, surfaceGmlId, attributes, quality,
            new SurfaceGeometry(geometryGmlId, QualityResult.Valid, GeometryType.TriangulatedSurface, [.. posLists])));
        return true;
    }

    /// <summary>
    /// Normalerweise entsteht aus dem einzigen Außenring eines Blocks ein Polygon derselben
    /// semantischen Surface; Innenringe werden geometrisch dem kleinsten umschließenden Außenring
    /// zugeordnet. Hat ein Block MEHRERE unabhängige Außenringe, wird -- Invariante 4 -- JEDER
    /// Außenring (mit seinen eigenen Löchern) eine EIGENE Surface, nicht ein zusätzliches Polygon
    /// derselben Surface.
    /// </summary>
    private static bool TryAddPolygonSurfaces(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, Surface? sourceSurface,
        Dictionary<int, int> componentCounters, string buildingGmlId, int outputPartIndex,
        Dictionary<int, string>? mergedAbsorbed,
        List<Surface> surfaces, List<Vector256<double>> points,
        List<int> ringPointOffsets, ref Vector256<double> min, ref Vector256<double> max,
        out SurfaceExportFailure failure)
    {
        failure = default;
        // Dominante Achse der Block-Ebene EINMAL bestimmen (alle Ringe eines Blocks -- Aussenring UND
        // Loecher -- liegen in derselben Ebene): fuer die Loch-Zuordnung wird diese Achse fallen
        // gelassen statt auf die gefittete lokale Ebenenbasis zu projizieren, siehe ExportRing-Doku.
        int dropAxis = DominantAxis(block.Plane.Normal);
        double scale = double.Exp10(precision.Decimals);

        ExportRing[] exteriors;
        List<ExportRing>[] holesByExterior;

        if (block.WallPlaneSplitException)
        {
            // Ausnahme: ALLE Boundary-Zyklen exportieren (jede Nahtkante genau einmal pro Patch).
            if (!TryCollectAllSplitBoundaryVertexRings(mesh, block, out var vertexRings)
                || vertexRings.Count == 0)
            {
                failure = new(HealingFailureReason.FixedRingInvalid, block.Index);
                return false;
            }
            exteriors = new ExportRing[vertexRings.Count];
            for (int i = 0; i < vertexRings.Count; i++)
            {
                var pts = new Vector256<double>[vertexRings[i].Count];
                var local2D = new (long U, long V)[pts.Length];
                for (int p = 0; p < pts.Length; p++)
                {
                    pts[p] = mesh.GetFinalPoint(block, vertexRings[i][p]);
                    local2D[p] = ToLocal2D(pts[p], scale, dropAxis);
                }
                // Nullkanten / flache Ringe verwerfen.
                bool degenerate = false;
                for (int p = 0; p < pts.Length; p++)
                {
                    var prev = pts[(p - 1 + pts.Length) % pts.Length];
                    var cur = pts[p];
                    if (cur[0] == prev[0] && cur[1] == prev[1] && cur[2] == prev[2])
                    {
                        degenerate = true;
                        break;
                    }
                }
                double area = VectorExtensions.CalculatePolygonArea(pts, block.Plane.Normal);
                if (degenerate || area <= precision.DecimalsThresholdSquared)
                {
                    failure = new(HealingFailureReason.RoundedRingAreaCollapsed, block.Index);
                    return false;
                }
                exteriors[i] = new ExportRing(pts, local2D, area);
            }
            holesByExterior = new List<ExportRing>[exteriors.Length];
            for (int i = 0; i < holesByExterior.Length; i++)
                holesByExterior[i] = [];
        }
        else
        {
            exteriors = new ExportRing[block.ExteriorBoundaryRingStarts.Count];
            for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
            {
                if (!TryCollectExportRing(in precision, mesh, block,
                    block.ExteriorBoundaryRingStarts[exteriorIndex], dropAxis, scale,
                    out exteriors[exteriorIndex], out var ringFailure))
                {
                    failure = new(ringFailure, block.Index,
                        Ring: block.ExteriorBoundaryRingStarts[exteriorIndex]);
                    return false;
                }
            }

            holesByExterior = new List<ExportRing>[exteriors.Length];
            for (int i = 0; i < holesByExterior.Length; i++) holesByExterior[i] = [];
            foreach (var start in block.InteriorBoundaryRingStarts)
            {
                if (!TryCollectExportRing(
                    in precision, mesh, block, start, dropAxis, scale, out var hole, out var ringFailure))
                {
                    failure = new(ringFailure, block.Index, Ring: start);
                    return false;
                }
                int owner = FindSmallestContainingExterior(exteriors, hole.Local2D);
                if (owner < 0)
                {
                    failure = new(HealingFailureReason.InteriorRingWithoutExterior, block.Index, Ring: start);
                    return false;
                }
                holesByExterior[owner].Add(hole);
            }
        }

        // Kein nested lokales AddRing/AddPoint: local functions duerfen die ref-Parameter min/max des
        // umschliessenden Methodenkopfs nicht erfassen (CS1628) -- daher direkt inline in der Schleife.
        for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
        {
            var exterior = exteriors[exteriorIndex];
            var holes = holesByExterior[exteriorIndex];
            var posLists = new PosList[1 + holes.Count];

            foreach (var point in exterior.Points)
            {
                points.Add(point);
                min = Vector256.Min(min, point);
                max = Vector256.Max(max, point);
            }
            ringPointOffsets.Add(points.Count);
            posLists[0] = new PosList(QualityResult.Valid);

            for (int holeIndex = 0; holeIndex < holes.Count; holeIndex++)
            {
                foreach (var point in holes[holeIndex].Points)
                {
                    points.Add(point);
                    min = Vector256.Min(min, point);
                    max = Vector256.Max(max, point);
                }
                ringPointOffsets.Add(points.Count);
                posLists[holeIndex + 1] = new PosList(QualityResult.Valid);
            }

            ResolveComponentIdentity(buildingGmlId, outputPartIndex, surfaces.Count, block, sourceSurface,
                componentCounters, triangulated: false, mergedAbsorbed,
                out string surfaceGmlId, out string geometryGmlId,
                out var attributes, out var quality);
            surfaces.Add(new Surface(block.SurfaceType, surfaceGmlId, attributes, quality,
                new SurfaceGeometry(geometryGmlId, QualityResult.Valid, GeometryType.Polygon, posLists)));
        }
        return true;
    }

    /// <summary>
    /// Bestimmt GmlId/Attribute der nächsten exportierten Komponente einer Ursprungs-Surface
    /// (Invariante 4). Nutzer-Vorgabe (17. Juli 2026): alte, unveränderte IDs bleiben unangetastet --
    /// nur tatsächlich NEU ENTSTANDENE Elemente bekommen ein eigenes, von der Building-Id abgeleitetes
    /// Schema (<c>{BuildingGmlId}_{PartIndex}_{SurfaceIndex}_Face|Poly|TIN</c>, siehe
    /// <see cref="TryCreateHealedBuildingParts"/> für das analoge BuildingPart-Schema
    /// <c>{BuildingGmlId}_{PartIndex}_Part</c>) statt der bisherigen Ad-hoc-Suffixe
    /// (<c>__component_n</c>, <c>TIN_</c>-Präfix, <c>healed_{block.Index}</c>) -- eigenständig und
    /// unabhängig vom (möglicherweise abweichenden) Original-Namensschema, siehe CLAUDE.md.
    ///
    /// "Neu" bedeutet hier: (a) jede Komponente AB DER ZWEITEN einer Ursprungs-Surface (mehrere Blöcke
    /// oder mehrere Außenringe innerhalb eines Blocks teilen sich einen gemeinsamen, im Ursprungs-
    /// Surface-Index verankerten Zähler -- nur die ERSTE behält Surface-Id UND Attribute), (b) jede
    /// synthetische Lochfläche ohne Ursprungs-Surface, und (c) bei einer gelockerten, als Dreiecke statt
    /// Polygon exportierten Fläche (<paramref name="triangulated"/>) IMMER die GEOMETRIE-Id (nicht die
    /// Surface-Id -- die Fläche selbst bleibt identitätsgleich mit dem Original, nur ihre
    /// Repräsentation ändert sich strukturell von <c>gml:Polygon</c> zu <c>gml:TriangulatedSurface</c>).
    /// </summary>
    private static void ResolveComponentIdentity(
        string buildingGmlId, int partIndex, int surfaceIndex,
        SurfaceBlock block, Surface? sourceSurface, Dictionary<int, int> componentCounters,
        bool triangulated, Dictionary<int, string>? mergedAbsorbed,
        out string surfaceGmlId, out string geometryGmlId,
        out Dictionary<string, string> attributes, out QualityResult quality)
    {
        string newFaceId = $"{buildingGmlId}_{partIndex}_{surfaceIndex}_Face";
        string newGeometryId = $"{buildingGmlId}_{partIndex}_{surfaceIndex}_{(triangulated ? "TIN" : "Poly")}";

        int componentNumber = 0;
        if (sourceSurface is not null)
        {
            componentNumber = componentCounters.TryGetValue(block.SourceSurfaceIndex, out int c) ? c : 0;
            componentCounters[block.SourceSurfaceIndex] = componentNumber + 1;
            attributes = componentNumber == 0
                ? new Dictionary<string, string>(sourceSurface.Attributes, StringComparer.Ordinal)
                : [];
            surfaceGmlId = componentNumber == 0 ? sourceSurface.GmlId : newFaceId;
            geometryGmlId = componentNumber == 0 && !triangulated ? sourceSurface.Geometry.GmlId : newGeometryId;
        }
        else
        {
            attributes = [];
            surfaceGmlId = newFaceId;
            geometryGmlId = newGeometryId;
        }

        quality = BuildSurfaceRepairQuality(
            block, sourceSurface, componentNumber, mergedAbsorbed, surfaceGmlId);
    }

    /// <summary>
    /// Heilungsdokumentation je Ausgabe-Surface (Quality ADE Stufe B): surface-identitätsrelevante
    /// Reparaturen werden als einzelne <see cref="RepairAction"/>s direkt an der betroffenen Surface
    /// persistiert (Lochschluss, Komponenten-Split, Merge-Überlebende, Ebenenlockerung) --
    /// Massenoperationen dagegen nur Building-weit aggregiert, siehe <c>Healer.BuildBuildingRepairs</c>.
    /// </summary>
    private static QualityResult BuildSurfaceRepairQuality(
        SurfaceBlock block, Surface? sourceSurface, int componentNumber,
        Dictionary<int, string>? mergedAbsorbed, string surfaceGmlId)
    {
        List<RepairAction>? repairs = null;
        var target = new GeometryTarget(GeometryTargetKind.Surface, surfaceGmlId);

        if (sourceSurface is null)
            Add(new RepairAction(QualityCodes.SurfaceHoleFilled, RepairOutcome.Applied,
                QualityStage.Healing, target, [],
                [new QualityParameter("method", block.HoleFilledViaEarClip ? "ear-clip" : "plane")]));
        else if (componentNumber > 0 && !block.WallPlaneSplitException)
            Add(new RepairAction(QualityCodes.SurfaceSplitComponent, RepairOutcome.Applied,
                QualityStage.Healing, target, [],
                [new QualityParameter("originalSurface", sourceSurface.GmlId)]));

        if (block.WallPlaneSplitException)
        {
            var wallSplitParams = new List<QualityParameter>
            {
                new("reason", "nonplanar-exception"),
                new("maxResidual", block.WallPlaneSplitMaxResidual.ToString("G6", CultureInfo.InvariantCulture)),
                new("patchIndex", componentNumber.ToString(CultureInfo.InvariantCulture)),
            };
            if (sourceSurface is not null)
                wallSplitParams.Add(new QualityParameter("originalSurface", sourceSurface.GmlId));
            Add(new RepairAction(QualityCodes.SurfaceWallPlaneSplit, RepairOutcome.Applied,
                QualityStage.Healing, target, [], [.. wallSplitParams]));
        }

        if (sourceSurface is not null && componentNumber == 0 && mergedAbsorbed is not null
            && mergedAbsorbed.TryGetValue(block.SourceSurfaceIndex, out string? absorbed))
            Add(new RepairAction(QualityCodes.SurfaceMergedNeighbors, RepairOutcome.Applied,
                QualityStage.Healing, target, [],
                [new QualityParameter("absorbed", absorbed)]));

        if (block.PlaneConstraintRelaxed)
            Add(new RepairAction(QualityCodes.SurfacePlaneRelaxed, RepairOutcome.Applied,
                QualityStage.Healing, target, [],
                [new QualityParameter("exportedAsTriangles", block.ExportAsTriangles ? "true" : "false")]));

        if (block.ReclassifiedFromRoof)
            Add(new RepairAction(QualityCodes.SurfaceTypeReclassified, RepairOutcome.Applied,
                QualityStage.Healing, target, [],
                [new QualityParameter("from", "Roof"), new QualityParameter("to", "Wall")]));

        return repairs is null
            ? QualityResult.Valid
            : new QualityResult(ValidationStatus.Valid, [], [.. repairs]);

        void Add(RepairAction repair) => (repairs ??= []).Add(repair);
    }

    private static bool TryCollectExportRing(
        in Precision precision,
        SolidMesh mesh,
        SurfaceBlock block,
        HalfEdgeId start,
        int dropAxis,
        double scale,
        out ExportRing ring,
        out HealingFailureReason failure)
    {
        ring = null!;
        failure = HealingFailureReason.None;
        Vector256<double>[] points;
        if (block.WallPlaneSplitException)
        {
            // Ausnahme: Surface-Rand über Vertex-Kette aller Boundary-Kanten (inkl. Real–Real-
            // Patch-Nähte). Liefert dieselben Kanten in beiden Richtungen an der Naht → watertight.
            if (!TryCollectSplitBlockBoundaryPoints(mesh, block, start, out points)
                && !TryCollectAnySplitBlockBoundaryPoints(mesh, block, out points))
            {
                failure = HealingFailureReason.FixedRingInvalid;
                return false;
            }
        }
        else
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var halfEdges))
            {
                failure = HealingFailureReason.FixedRingInvalid;
                return false;
            }
            points = new Vector256<double>[halfEdges.Length];
            for (int pointIndex = 0; pointIndex < halfEdges.Length; pointIndex++)
                points[pointIndex] = mesh.GetFinalPoint(block, mesh.OriginVertex(halfEdges[pointIndex]));
        }

        var local2D = new (long U, long V)[points.Length];
        for (int pointIndex = 0; pointIndex < points.Length; pointIndex++)
            local2D[pointIndex] = ToLocal2D(points[pointIndex], scale, dropAxis);

        // Ein Ring darf sich an EINEM Punkt selbst beruehren (Loch beruehrt Aussenrand, oder ein
        // Ring beruehrt sich selbst -- topologisch derselbe Fall, siehe Nutzer-Klarstellung im
        // Abschnitt "Stitching und Orientierung"); das zerlegt die Flaeche nicht in mehrere
        // Komponenten. Nur eine Wiederholung an UNMITTELBAR AUFEINANDERFOLGENDEN Ringpositionen ist
        // eine echte Degenerierung (Kante der Laenge 0).
        for (int pointIndex = 0; pointIndex < points.Length; pointIndex++)
        {
            var previous = points[(pointIndex - 1 + points.Length) % points.Length];
            var current = points[pointIndex];
            if (current[0] == previous[0] && current[1] == previous[1] && current[2] == previous[2])
            {
                failure = HealingFailureReason.RoundedRingVertexCollision;
                return false; // echte Nullkante zwischen zwei aufeinanderfolgenden Ringpositionen.
            }
        }

        double area = VectorExtensions.CalculatePolygonArea(points, block.Plane.Normal);
        if (area <= precision.DecimalsThresholdSquared)
        {
            failure = HealingFailureReason.RoundedRingAreaCollapsed;
            return false;
        }
        ring = new ExportRing(points, local2D, area);
        return true;
    }

    /// <summary>
    /// Boundary-Ring(e) für Wall-Plane-Split-Patches: alle Kanten mit Twin=Ghost/anderer Block,
    /// zerlegt in elementare Zyklen (jede Boundary-Kante genau einmal). So fehlen keine
    /// Inter-Patch-Nähte → watertight.
    /// </summary>
    private static bool TryCollectSplitBlockBoundaryPoints(
        SolidMesh mesh, SurfaceBlock block, HalfEdgeId preferredStart, out Vector256<double>[] points)
    {
        points = [];
        if (!TryCollectAllSplitBoundaryVertexRings(mesh, block, out var rings) || rings.Count == 0)
            return false;

        var preferVertex = VertexId.Ghost;
        if (preferredStart.Value >= 0 && preferredStart.Value < mesh.TriVerts.Count
            && mesh.TriSurface[SolidMesh.TriangleOf(preferredStart)] == block.Index.Value
            && IsBlockBoundaryEdge(mesh, block, preferredStart))
            preferVertex = mesh.OriginVertex(preferredStart);

        List<VertexId>? chosen = null;
        if (!preferVertex.IsGhost)
        {
            foreach (var r in rings)
            {
                if (r.Contains(preferVertex))
                {
                    chosen = r;
                    break;
                }
            }
        }
        chosen ??= rings[0];

        points = new Vector256<double>[chosen.Count];
        for (int i = 0; i < chosen.Count; i++)
            points[i] = mesh.GetFinalPoint(block, chosen[i]);
        return points.Length >= 3;
    }

    private static bool TryCollectAnySplitBlockBoundaryPoints(
        SolidMesh mesh, SurfaceBlock block, out Vector256<double>[] points)
        => TryCollectSplitBlockBoundaryPoints(mesh, block, preferredStart: HalfEdgeId.None, out points);

    private static bool IsBlockBoundaryEdge(SolidMesh mesh, SurfaceBlock block, HalfEdgeId halfEdge)
    {
        var twin = mesh.Twin(halfEdge);
        var other = SolidMesh.TriangleOf(twin);
        if (mesh.IsGhostTriangle(other))
            return true;
        return mesh.TriSurface[other] != block.Index.Value;
    }

    /// <summary>
    /// Alle Boundary-Zyklen des Blocks (jede gerichtete Boundary-Kante genau einmal).
    /// Intern auch für Pre-Commit von <c>EmbeddedAppendageMerge</c> (Export-Parität).
    /// </summary>
    internal static bool TryCollectAllSplitBoundaryVertexRings(
        SolidMesh mesh, SurfaceBlock block, out List<List<VertexId>> rings)
    {
        rings = [];
        var unused = new HashSet<(VertexId a, VertexId b)>();
        var outgoing = new Dictionary<VertexId, List<VertexId>>();
        foreach (var t in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(t))
                continue;
            for (int c = 0; c < 3; c++)
            {
                var he = t.Edge(c);
                if (!IsBlockBoundaryEdge(mesh, block, he))
                    continue;
                var a = mesh.OriginVertex(he);
                var b = mesh.DestVertex(he);
                if (a == b || a == VertexId.Ghost || b == VertexId.Ghost)
                    continue;
                if (!unused.Add((a, b)))
                    continue;
                if (!outgoing.TryGetValue(a, out var list))
                    outgoing[a] = list = [];
                list.Add(b);
            }
        }
        if (unused.Count < 3)
            return false;

        while (unused.Count > 0)
        {
            var start = VertexId.Ghost;
            foreach (var e in unused)
            {
                start = e.a;
                break;
            }
            if (start.IsGhost)
                break;

            var ring = new List<VertexId>();
            var current = start;
            int guard = unused.Count + 8;
            bool closed = false;
            while (guard-- > 0)
            {
                if (!outgoing.TryGetValue(current, out var nexts))
                    return false;
                var chosen = VertexId.Ghost;
                foreach (var n in nexts.OrderBy(static x => x.Value))
                {
                    if (unused.Contains((current, n)))
                    {
                        chosen = n;
                        break;
                    }
                }
                if (chosen.IsGhost)
                    return false;
                unused.Remove((current, chosen));
                ring.Add(current);
                current = chosen;
                if (current == start)
                {
                    closed = true;
                    break;
                }
            }
            if (!closed || ring.Count < 3)
                return false;
            rings.Add(ring);
        }
        return rings.Count > 0;
    }

    private static int DominantAxis(Vector256<double> normal)
    {
        double ax = Math.Abs(normal[0]), ay = Math.Abs(normal[1]), az = Math.Abs(normal[2]);
        return az >= ax && az >= ay ? 2 : (ay >= ax ? 1 : 0);
    }

    private static (long U, long V) ToLocal2D(Vector256<double> point, double scale, int dropAxis)
    {
        long x = (long)Math.Round(point[0] * scale, MidpointRounding.ToEven);
        long y = (long)Math.Round(point[1] * scale, MidpointRounding.ToEven);
        long z = (long)Math.Round(point[2] * scale, MidpointRounding.ToEven);
        return dropAxis switch
        {
            0 => (y, z),
            1 => (x, z),
            _ => (x, y),
        };
    }

    /// <summary>
    /// Bestimmt den kleinsten Außenring, dem ein Loch-Ring zuzuordnen ist. Berührt der Loch-Ring
    /// einen Außenring in einem gemeinsamen Vertex (Loch berührt Aussenrand -- topologisch zulässige
    /// Verbindung, siehe Nutzer-Klarstellung im Abschnitt "Stitching und Orientierung"), IST diese
    /// Berührung bereits die Zugehörigkeit: ein Ray-Cast-Test an einem exakt auf dem Aussenring
    /// liegenden Punkt wäre unentscheidbar/entartet. Nur wenn kein gemeinsamer Vertex existiert,
    /// greift der Punkt-in-Polygon-Test -- über ALLE Loch-Punkte, nicht nur den ersten, da ein
    /// einzelner Punkt zufällig exakt auf einer Außenring-Kante liegen kann, ohne dass ein echter
    /// gemeinsamer Vertex vorliegt.
    /// </summary>
    private static int FindSmallestContainingExterior(ExportRing[] exteriors, (long U, long V)[] holePoints)
    {
        int owner = FindSmallestExteriorSharingVertex(exteriors, holePoints);
        if (owner >= 0)
            return owner;

        foreach (var holePoint in holePoints)
        {
            owner = FindSmallestContainingExterior(exteriors, holePoint.U, holePoint.V);
            if (owner >= 0)
                return owner;
        }
        return -1;
    }

    private static int FindSmallestExteriorSharingVertex(ExportRing[] exteriors, (long U, long V)[] holePoints)
    {
        int owner = -1;
        double ownerArea = double.MaxValue;
        for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
        {
            var exterior = exteriors[exteriorIndex];
            if (exterior.Area >= ownerArea)
                continue;
            bool shares = false;
            foreach (var holePoint in holePoints)
            {
                foreach (var exteriorPoint in exterior.Local2D)
                {
                    if (holePoint.U != exteriorPoint.U || holePoint.V != exteriorPoint.V)
                        continue;
                    shares = true;
                    break;
                }
                if (shares) break;
            }
            if (!shares)
                continue;
            owner = exteriorIndex;
            ownerArea = exterior.Area;
        }
        return owner;
    }

    private static int FindSmallestContainingExterior(ExportRing[] exteriors, long queryU, long queryV)
    {
        int owner = -1;
        double ownerArea = double.MaxValue;
        for (int exteriorIndex = 0; exteriorIndex < exteriors.Length; exteriorIndex++)
        {
            var exterior = exteriors[exteriorIndex];
            if (exterior.Area >= ownerArea
                || !TryClassifyPointInRing(exterior.Local2D, queryU, queryV, out bool inside) || !inside)
                continue;
            owner = exteriorIndex;
            ownerArea = exterior.Area;
        }
        return owner;
    }

    /// <summary>
    /// Acht fest verdrahtete 2D-Kandidatenrichtungen für <see cref="TryClassifyPointInRing"/> -- dieselbe
    /// Fallback-Kette-statt-Konsens-Idee wie <see cref="SolidValidation"/>: die erste Richtung, für die
    /// KEINE Ringkante exakt entartet (Ringvertex exakt auf der "Scanlinie" des Abfragepunkts), liefert
    /// das Ergebnis. Keine Achsenausrichtung als einzige Option, da LOD2-Grundrisse in der lokalen
    /// 2D-Projektion oft exakt achsenparallele Kanten haben.
    /// </summary>
    private static readonly (long U, long V)[] ContainmentRayDirections2D =
    [
        (1, 0),
        (0, 1),
        (1, 3),
        (-2, 5),
        (7, -4),
        (-5, -9),
        (11, 6),
        (-8, -13),
    ];

    /// <summary>
    /// Exakter Punkt-in-Polygon-Test (Kreuzungszahl-Parität) in ganzzahliger Arithmetik -- Ersatz für
    /// den vorherigen `double`-Scanline-Test mit Division. Für eine Kandidatenrichtung <c>D=(du,dv)</c>
    /// wird jeder Ringpunkt <c>P</c> relativ zum Abfragepunkt <c>Q</c> in "Distanz entlang D"
    /// (<c>w = D·(P-Q)</c>) und "Höhe quer zu D" (<c>h = D×(P-Q)</c>) zerlegt -- dieselbe klassische
    /// Scanline-Kreuzungszahl-Idee wie zuvor, nur mit D statt der festen U-Achse als "horizontal" und
    /// ohne Division: der Kreuzungspunkt einer Kante mit der Scanlinie liegt in Vorwärtsrichtung (t&gt;0)
    /// genau dann, wenn <c>crossVal = w(A)·h(B) − w(B)·h(A)</c> und <c>h(B) − h(A)</c> dasselbe
    /// Vorzeichen haben; <c>crossVal == 0</c> ist die exakte Entartung (Ringvertex exakt auf der
    /// Scanlinie von <c>D</c>) -- dann wird die nächste Kandidatenrichtung versucht statt zu raten.
    /// </summary>
    private static bool TryClassifyPointInRing(
        (long U, long V)[] ring, long queryU, long queryV, out bool inside)
    {
        foreach (var (du, dv) in ContainmentRayDirections2D)
        {
            int crossings = 0;
            bool degenerate = false;
            var (au, av) = ring[^1];
            Int128 wPrevious = ((Int128)du * (au - queryU)) + ((Int128)dv * (av - queryV));
            Int128 hPrevious = ((Int128)du * (av - queryV)) - ((Int128)dv * (au - queryU));

            foreach (var (bu, bv) in ring)
            {
                Int128 wCurrent = ((Int128)du * (bu - queryU)) + ((Int128)dv * (bv - queryV));
                Int128 hCurrent = ((Int128)du * (bv - queryV)) - ((Int128)dv * (bu - queryU));

                if ((hPrevious > 0) != (hCurrent > 0))
                {
                    Int128 crossVal = (wPrevious * hCurrent) - (wCurrent * hPrevious);
                    if (crossVal == 0) { degenerate = true; break; }
                    if ((crossVal > 0) == (hCurrent - hPrevious > 0)) crossings++;
                }

                (wPrevious, hPrevious) = (wCurrent, hCurrent);
            }

            if (degenerate) continue;
            inside = (crossings % 2) != 0;
            return true;
        }

        // Alle acht Kandidatenrichtungen exakt entartet -- praktisch nie erwartet. Konservativ als
        // "nicht zuordenbar" werten statt zu raten; der Aufrufer meldet dann "interior-ring-without-
        // exterior" statt eine moeglicherweise falsche Zuordnung zu treffen.
        inside = false;
        return false;
    }
}

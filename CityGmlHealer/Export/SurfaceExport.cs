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
/// Solid-Validierungs-Invariante 4 (CLAUDE.md): jede Ausgabe-Surface enthält genau EINE zusammen-
/// hängende Komponente -- entweder ein Polygon (ein Außenring + ggf. Löcher desselben Blocks) oder ein
/// TriangulatedSurface (alle realen CDT-Dreiecke EINES Blocks als kompakte Ringliste ohne Loch-
/// Hierarchie, NICHT als einzelne Polygone -- das spart bei gelockerten, nicht mehr planaren Surfaces
/// massiv Ausgabegröße). Erzeugt ein Block mehrere unabhängige Außenringe (mehrere getrennte Ränder
/// EINES Winding-Blocks) oder erzeugt eine Ursprungs-Surface mehrere unabhängige Blöcke im selben
/// Solid, wird jede Komponente eine EIGENE Surface: die erste behält GmlId/Typ/Attribute der Ursprungs-
/// Surface, weitere bekommen eine abgeleitete <c>__component_n</c>-GmlId und denselben Typ (Attribute
/// gehören nur der ersten Komponente).
/// </summary>
public static class SurfaceExport
{
    private sealed record ExportRing(Vector256<double>[] Points, Vector128<double>[] LocalPoints,
        double Area);

    internal readonly record struct SurfaceExportFailure(
        string Reason, int Block = -1, int Triangle = -1, int Ring = -1);

    /// <summary>
    /// Liefert bei Erfolg ein Element je Zusammenhangskomponente (Solid) in <paramref name="mesh"/>
    /// -- über ALLE BuildingParts von <paramref name="building"/> hinweg (Building-weite Heilung).
    /// Mehr als ein Ergebnis-Teil bekommt einen abgeleiteten <c>PartGmlId</c>-Suffix ("_solid1",
    /// "_solid2", ...), damit die Teile in der Datenbank eindeutig bleiben.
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
        out SurfaceExportFailure failure)
    {
        healedBuildingParts = building.BuildingParts;
        failure = default;
        var surfaceOffsets = building.BuildingPartSurfaceOffsets();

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
            int primaryPartIndex = ResolvePrimaryPartIndex(surfaceOffsets, blocks);
            var primaryPart = building.BuildingParts[primaryPartIndex];
            // Eine Solid-Komponente kann durch Stitching aus mehreren URSPRÜNGLICH getrennten
            // BuildingParts entstanden sein (das ist ein gewuenschtes Ergebnis der Building-weiten
            // Heilung, kein Fehler) -- dann gibt es keine einzelne sinnvolle Ursprungs-PartGmlId mehr,
            // und der Name faellt auf ein rein synthetisches "solidN" unter der Building-Id zurueck.
            bool spansMultipleParts = BlocksSpanMultipleParts(surfaceOffsets, blocks, primaryPartIndex);
            string? partGmlId = spansMultipleParts
                ? $"solid{solidNumber}"
                : byComponent.Count > 1
                    ? (string.IsNullOrEmpty(primaryPart.PartGmlId) ? $"solid{solidNumber}" : $"{primaryPart.PartGmlId}_solid{solidNumber}")
                    : primaryPart.PartGmlId;

            if (!TryBuildOnePart(
                in precision, mesh, building, surfaceOffsets, primaryPart, blocks, partGmlId, out var part, out failure))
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

    private static bool TryBuildOnePart(
        in Precision precision,
        SolidMesh mesh,
        Building building,
        int[] surfaceOffsets,
        BuildingPart primaryPart,
        List<SurfaceBlock> blocks,
        string? partGmlId,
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
                failure = new("block-has-no-boundary", block.Index);
                return false; // nach Stitching + HoleClosing sollte jeder verbliebene Block mind. einen Randring haben
            }

            var sourceSurface = ResolveSourceSurface(building, surfaceOffsets, block.SourceSurfaceIndex);

            bool added = block.ExportAsTriangles
                ? TryAddTriangulatedSurface(in precision, mesh, block, sourceSurface, componentCounters,
                    surfaces, points, ringPointOffsets, ref min, ref max, out failure)
                : TryAddPolygonSurfaces(in precision, mesh, block, sourceSurface, componentCounters,
                    surfaces, points, ringPointOffsets, ref min, ref max, out failure);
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
    /// Gelockerte, nicht mehr planare Surfaces (<see cref="SurfaceBlock.ExportAsTriangles"/>): alle
    /// realen CDT-Dreiecke EINES Blocks werden EIN TriangulatedSurface (ein Ring je Dreieck), statt
    /// wie zuvor ein eigenes Polygon je Dreieck -- massive Ausgabe-Ersparnis bei gleicher Information.
    /// </summary>
    private static bool TryAddTriangulatedSurface(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, Surface? sourceSurface,
        Dictionary<int, int> componentCounters, List<Surface> surfaces, List<Vector256<double>> points,
        List<int> ringPointOffsets, ref Vector256<double> min, ref Vector256<double> max,
        out SurfaceExportFailure failure)
    {
        failure = default;
        var posLists = new List<PosList>();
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
            failure = new("block-has-no-real-triangles", block.Index);
            return false;
        }

        ResolveComponentIdentity(block, sourceSurface, componentCounters, localIndexInBlock: 0,
            triangulated: true, out string surfaceGmlId, out string geometryGmlId, out var attributes);
        surfaces.Add(new Surface(block.SurfaceType, surfaceGmlId, attributes, QualityResult.Valid,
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
        Dictionary<int, int> componentCounters, List<Surface> surfaces, List<Vector256<double>> points,
        List<int> ringPointOffsets, ref Vector256<double> min, ref Vector256<double> max,
        out SurfaceExportFailure failure)
    {
        failure = default;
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
            int owner = FindSmallestContainingExterior(exteriors, hole.LocalPoints);
            if (owner < 0)
            {
                failure = new("interior-ring-without-exterior", block.Index, Ring: start);
                return false;
            }
            holesByExterior[owner].Add(hole);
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

            ResolveComponentIdentity(block, sourceSurface, componentCounters, exteriorIndex,
                triangulated: false, out string surfaceGmlId, out string geometryGmlId, out var attributes);
            surfaces.Add(new Surface(block.SurfaceType, surfaceGmlId, attributes, QualityResult.Valid,
                new SurfaceGeometry(geometryGmlId, QualityResult.Valid, GeometryType.Polygon, posLists)));
        }
        return true;
    }

    /// <summary>
    /// Bestimmt GmlId/Attribute der nächsten exportierten Komponente einer Ursprungs-Surface
    /// (Invariante 4). Für echte Ursprungs-Surfaces (<see cref="SurfaceBlock.SourceSurfaceIndex"/>
    /// &gt;= 0) laufen sowohl mehrere Blöcke als auch mehrere Außenringe INNERHALB eines Blocks über
    /// denselben, im Ursprungs-Surface-Index verankerten Zähler: die erste Komponente behält
    /// GmlId/Attribute, jede weitere bekommt eine abgeleitete <c>__component_n</c>-Id ohne Attribute.
    /// Synthetische Lochflächen (kein Ursprungs-Surface) brauchen keinen geteilten Zähler -- der
    /// Blockindex macht sie bereits eindeutig, nur mehrere Außenringe DESSELBEN Blocks bekommen den
    /// lokalen Index angehängt.
    ///
    /// <paramref name="triangulated"/>: Die Ursprungs-Geometrie-Id stammt bei einer gelockerten
    /// Surface (<see cref="SurfaceBlock.ExportAsTriangles"/>) meist aus einem ursprünglichen
    /// <c>gml:Polygon</c> (reale Ids beginnen oft mit "Poly_..."). Unverändert übernommen wäre das
    /// irreführend, sobald daraus ein TriangulatedSurface (TIN) exportiert wird -- deshalb bekommt
    /// die Geometrie-Id in diesem Fall ein eigenes <c>TIN_</c>-Präfix statt der rohen Polygon-Id.
    /// </summary>
    private static void ResolveComponentIdentity(
        SurfaceBlock block, Surface? sourceSurface, Dictionary<int, int> componentCounters,
        int localIndexInBlock, bool triangulated, out string surfaceGmlId, out string geometryGmlId,
        out Dictionary<string, string> attributes)
    {
        if (sourceSurface is not null)
        {
            int n = componentCounters.TryGetValue(block.SourceSurfaceIndex, out int c) ? c : 0;
            componentCounters[block.SourceSurfaceIndex] = n + 1;
            string baseGeometryId = triangulated
                ? $"TIN_{sourceSurface.Geometry.GmlId}"
                : sourceSurface.Geometry.GmlId;
            if (n == 0)
            {
                surfaceGmlId = sourceSurface.GmlId;
                geometryGmlId = baseGeometryId;
                attributes = new Dictionary<string, string>(sourceSurface.Attributes, StringComparer.Ordinal);
                return;
            }
            surfaceGmlId = $"{sourceSurface.GmlId}__component_{n + 1}";
            geometryGmlId = $"{baseGeometryId}__component_{n + 1}";
            attributes = [];
            return;
        }

        string baseId = $"healed_{block.Index}";
        surfaceGmlId = localIndexInBlock == 0 ? baseId : $"{baseId}__component_{localIndexInBlock + 1}";
        geometryGmlId = triangulated ? $"TIN_{surfaceGmlId}" : surfaceGmlId;
        attributes = [];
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
        for (int pointIndex = 0; pointIndex < halfEdges.Length; pointIndex++)
        {
            var point = mesh.GetFinalPoint(block, mesh.OriginVertex(halfEdges[pointIndex]));
            points[pointIndex] = point;
            localPoints[pointIndex] = block.Plane.ProjectToLocal(point);
        }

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
                failure = "rounded-ring-vertex-collision";
                return false; // echte Nullkante zwischen zwei aufeinanderfolgenden Ringpositionen.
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

    /// <summary>
    /// Bestimmt den kleinsten Außenring, dem ein Loch-Ring zuzuordnen ist. Berührt der Loch-Ring
    /// einen Außenring in einem gemeinsamen Vertex (Loch berührt Aussenrand -- topologisch zulässige
    /// Verbindung, siehe Nutzer-Klarstellung im Abschnitt "Stitching und Orientierung"), IST diese
    /// Berührung bereits die Zugehörigkeit: ein Ray-Cast-Test an einem exakt auf dem Aussenring
    /// liegenden Punkt wäre unentscheidbar/entartet. Nur wenn kein gemeinsamer Vertex existiert,
    /// greift der klassische Punkt-in-Polygon-Test -- über ALLE Loch-Punkte, nicht nur den ersten,
    /// da ein einzelner Punkt zufällig exakt auf einer Außenring-Kante liegen kann, ohne dass ein
    /// echter gemeinsamer Vertex vorliegt.
    /// </summary>
    private static int FindSmallestContainingExterior(ExportRing[] exteriors, Vector128<double>[] holePoints)
    {
        int owner = FindSmallestExteriorSharingVertex(exteriors, holePoints);
        if (owner >= 0)
            return owner;

        foreach (var holePoint in holePoints)
        {
            owner = FindSmallestContainingExterior(exteriors, holePoint);
            if (owner >= 0)
                return owner;
        }
        return -1;
    }

    private static int FindSmallestExteriorSharingVertex(ExportRing[] exteriors, Vector128<double>[] holePoints)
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
                foreach (var exteriorPoint in exterior.LocalPoints)
                {
                    if (holePoint[0] != exteriorPoint[0] || holePoint[1] != exteriorPoint[1])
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

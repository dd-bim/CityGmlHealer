using CityGmlElements.Elements;
using CityGmlElements.Quality;

using CityGmlGeometry;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

namespace CityGmlHealer;

/// <summary>
/// Zentraler Healer-Einstiegspunkt. Kernidee (siehe Memory
/// <c>plan_solid_wide_triangle_structure</c> RESET-Abschnitt für die Vorgeschichte): EIN globales
/// Dreiecksnetz (<see cref="SolidMesh"/>) für das GANZE <see cref="Building"/> (alle seine
/// BuildingParts zusammen -- Building-weite Heilung, siehe Typ-Doku von <see cref="Building"/>),
/// statt N getrennter Pro-Flaeche-Strukturen ODER N getrennter Meshes je BuildingPart. Pipeline-
/// Reihenfolge (bewaehrt, nur die Traegerstruktur ist neu):
/// <list type="number">
/// <item>Globale 3D-Deduplizierung + Ebenen-Fitting (<see cref="InitialGeometry"/>) über
///   <see cref="Building.Points"/> (alle Teile teilen bereits denselben Anchor). Die Originalkoordinaten
///   bleiben unveraendert; alle Folgeschritte verwenden virtuelle Vertex-IDs.</item>
/// <item><see cref="SurfaceIngest"/>: JEDE Flaeche JEDES Teils unabhaengig in <see cref="SolidMesh"/>
///   einfuegen (inkl. Constrain), jeder Ring bleibt einzeln referenzierbar
///   (<see cref="SurfaceBlock.BoundaryRingStarts"/>). <see cref="SurfaceBlock.SourceSurfaceIndex"/> ist
///   ein GLOBALER, Building-weiter Flächenindex (<see cref="Building.BuildingPartSurfaceOffsets"/>).</item>
/// <item><see cref="Stitching"/>: EIN globaler Durchlauf, ERST wenn alle Flaechen im Netz sind. BFS je
///   Zusammenhangskomponente (<see cref="SurfaceBlock.ComponentId"/> -- ein Building kann in mehrere,
///   sich hoechstens an einzelnen Kanten beruehrende Solids zerfallen, Nutzer-Erkenntnis; das gilt jetzt
///   auch ÜBER ursprünglich getrennte BuildingParts hinweg -- zwei echt benachbarte Teile werden dabei
///   sogar zu EINEM zusammenhängenden Solid verschmolzen), verwurzelt an einer Ground- oder eindeutig
///   nach oben zeigenden Roof-Flaeche (nie gespiegelt) -- Stitching und Orientierungspropagation sind
///   hier EIN Schritt, kein zweiter Cross-Check-Durchlauf. Liefert zusätzlich alle noch offenen
///   Randkanten für die nächste Phase.</item>
/// <item><see cref="HoleClosing"/> vereinheitlicht zuerst kollineare Randsegmentierungen
///   (A-C gegenüber A-B-C) durch lokale Splits und erneutes Stitching. Erst danach gilt jeder
///   verbleibende geschlossene Randzyklus als echtes Loch. Lochschluss bleibt VOR Merge, damit Merge
///   keine Loch-Sonderregeln braucht; ein echtes Loch wird genau wie eine
///   normale Flaechen-Erzeugung behandelt (Ghost-Randkette gibt die Polygongrenze vor, ihre Punkte
///   die Ebene), neue Flaeche bekommt <see cref="CityGmlElements.Elements.SurfaceType.None"/>.</item>
/// <item><see cref="SurfaceMerge"/>: koplanare, gestitchte Nachbarn verschmelzen nach gruppiertem
///   Plane-Fit durch vollständige Neu-Triangulation der vereinigten Randpolygone. Gemeinsame Nähte,
///   innere Strukturen und reine Seam-Vertices entfallen; 3D-Punkte werden dabei NICHT bewegt. Eine
///   Lochflaeche (SurfaceType.None) darf dabei mit JEDEM Nachbarn verschmelzen (nicht nur
///   gleichartigen), faellt selbst weg, der Nachbar behaelt seinen Typ. Bei zwei urspruenglichen
///   Surfaces gleichen Typs ueberlebt deterministisch die mit dem kleineren (jetzt: globalen) Quellindex;
///   ihre ID und Attribute bleiben erhalten, die Metadaten der entfallenden Surface werden vorerst
///   ignoriert.</item>
/// <item><see cref="CollinearCleanup"/> als eigene solid-weite Vereinfachungsphase: Jede physische
///   Solidkante wird auf entfernbaren Zwischenvertices untersucht. Bei einem Treffer werden alle
///   angrenzenden Surfaces gemeinsam und transaktional ohne diesen Vertex neu trianguliert. Dieser
///   Schritt kann das Solid erheblich vereinfachen und liegt bewusst erst nach Stitching, Lochschluss
///   und Merge, weil diese Phasen jeden Punkt noch als moeglichen Kantenmatch benoetigen.</item>
/// <item><see cref="CoordinateRepair"/> (Ende): bestimmt pro virtueller Vertex-ID genau eine auf
///   <see cref="Precision.Decimals"/> gerundete Koordinate und validiert sie gegen ALLE verbindlichen
///   anliegenden Ebenen. Nur unloesbare Plane-Zwaenge werden priorisiert gelockert; betroffene
///   nicht-dreieckige Surfaces werden als mehrere Dreieckspolygone derselben semantischen Surface
///   exportiert.</item>
/// </list>
/// Lokale 2D-Koordinaten werden nirgends dauerhaft gespeichert, sondern bei Bedarf aus den (bis dahin
/// unveraenderten) 3D-Punkten ueber <c>Plane.ProjectToLocal</c> neu berechnet.
/// </summary>
public static class Healer
{
    /// <summary>
    /// Liefert bei Erfolg EIN ODER MEHRERE geheilte <see cref="BuildingPart"/>s -- ein Building kann in
    /// mehrere, sich höchstens an einzelnen Kanten berührende Solids zerfallen (z. B. Haupthaus + Anbau,
    /// egal ob diese ursprünglich ein oder mehrere BuildingParts waren), siehe
    /// <see cref="Healing.Stitching"/>-Typ-Doku und <see cref="Mesh.SurfaceBlock.ComponentId"/>. Bei
    /// Misserfolg immer ALLE ursprünglichen BuildingParts des Buildings (unverändert), da eine
    /// Building-weite Heilung nur ganz gelingt oder ganz scheitert -- passend zur bereits zuvor
    /// geltenden Alles-oder-nichts-Ausgabesemantik in <c>citygml2sqlite/Program.cs</c>.
    /// </summary>
    public static HealingResult Heal(
        in Precision precision, Building building, HealingMetrics? metrics = null)
    {
        foreach (var buildingPart in building.BuildingParts)
        {
            if (!buildingPart.IsValid)
                return HealingResult.FailureForBuilding(building, HealingStatus.InvalidInput, null,
                    "input-quality-invalid",
                    new QualityParameter("part", buildingPart.PartGmlId ?? buildingPart.BuildingGmlId),
                    new QualityParameter("status", buildingPart.Quality.Status.ToString()));
            if (!buildingPart.HasValidLayout())
                return HealingResult.FailureForBuilding(building, HealingStatus.InvalidInput, null,
                    "input-layout-invalid",
                    new QualityParameter("part", buildingPart.PartGmlId ?? buildingPart.BuildingGmlId));
        }

        var surfaceOffsets = building.BuildingPartSurfaceOffsets();
        HealingPhase? currentPhase = null;
        // Heilungsdokumentation (Quality ADE Stufe B): sammelt die tatsaechlich ausgefuehrten
        // Reparaturen dieses Durchlaufs, siehe HealingLog-Typ-Doku.
        var log = new HealingLog();
        try
        {
            var mesh = new SolidMesh(building.Points, building.Anchor);

            bool prepared;
            SurfaceRingData?[] perSurfaceRings;
            currentPhase = HealingPhase.InitialGeometry;
            using (metrics?.Measure(HealingPhase.InitialGeometry) ?? default)
                prepared = InitialGeometry.TryPrepare(
                    in precision, building, mesh, out perSurfaceRings);
            if (!prepared)
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, "initial-geometry-failed");

            bool ingested;
            int failedSurfaceIndex;
            SurfaceIngestFailure ingestFailure;
            currentPhase = HealingPhase.SurfaceIngest;
            using (metrics?.Measure(HealingPhase.SurfaceIngest) ?? default)
                ingested = SurfaceIngest.TryIngestAll(
                    in precision, mesh, building, perSurfaceRings,
                    out failedSurfaceIndex, out ingestFailure);
            if (!ingested)
            {
                Building.TryResolveSurface(surfaceOffsets, failedSurfaceIndex,
                    out int failedPartIndex, out int failedLocalSurfaceIndex);
                var failedSurfaceGmlId = "unknown";
                if ((uint)failedPartIndex < (uint)building.BuildingParts.Length)
                {
                    var failedSurfaces = building.BuildingParts[failedPartIndex].Surfaces;
                    if ((uint)failedLocalSurfaceIndex < (uint)failedSurfaces.Length)
                        failedSurfaceGmlId = failedSurfaces[failedLocalSurfaceIndex].GmlId;
                }
                var details = new List<QualityParameter>(3);
                if (ingestFailure.ElementIndex >= 0)
                    details.Add(new QualityParameter("elementIndex",
                        ingestFailure.ElementIndex.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)));
                if (ingestFailure.VertexA >= 0)
                    details.Add(new QualityParameter("vertexA", ingestFailure.VertexA.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)));
                if (ingestFailure.VertexB >= 0)
                    details.Add(new QualityParameter("vertexB", ingestFailure.VertexB.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)));
                return HealingResult.FailureForBuildingAt(building, HealingStatus.Failed,
                    HealingPhase.SurfaceIngest, ingestFailure.Reason,
                    new GeometryTarget(GeometryTargetKind.Surface, failedSurfaceGmlId,
                        SurfaceIndex: failedLocalSurfaceIndex), [.. details]);
            }

            List<int> openHalfEdges = [];
            bool boundariesAligned = false;
            currentPhase = HealingPhase.StitchingAndBoundaryAlignment;
            using (metrics?.Measure(HealingPhase.StitchingAndBoundaryAlignment) ?? default)
            {
                for (int guard = 0; guard < 16; guard++)
                {
                    if (!Stitching.TryStitchAll(mesh, out openHalfEdges, out var stitchingFailure))
                        return BuildStitchingFailure(
                            building, surfaceOffsets, mesh, currentPhase.Value, stitchingFailure);
                    if (!HoleClosing.TryAlignOpenBoundaries(
                        in precision, mesh, openHalfEdges, log, out bool changed,
                        out var alignmentFailure))
                        return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                            currentPhase, alignmentFailure.Reason,
                            new QualityParameter("iteration", Invariant(guard)),
                            new QualityParameter("block", Invariant(alignmentFailure.Block)),
                            new QualityParameter("edge", Invariant(alignmentFailure.Edge)),
                            new QualityParameter("vertex", Invariant(alignmentFailure.Vertex)));
                    if (!changed)
                    {
                        boundariesAligned = true;
                        break;
                    }
                }
            }
            if (!boundariesAligned)
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, "boundary-alignment-iteration-limit",
                    new QualityParameter("limit", "16"));

            currentPhase = HealingPhase.HoleClosing;
            using (metrics?.Measure(HealingPhase.HoleClosing) ?? default)
                if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges, log))
                    return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                        currentPhase, "hole-closing-failed",
                        new QualityParameter("openHalfEdges", openHalfEdges.Count.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)));

            // Neue Lochflächen (eine plane Surface oder mehrere Ear-Clipping-Dreiecke) werden erst
            // durch diesen vollständigen Durchlauf orientiert und ihrer Solid-Komponente zugeordnet.
            if (openHalfEdges.Count > 0)
            {
                currentPhase = HealingPhase.Restitching;
                using (metrics?.Measure(HealingPhase.Restitching) ?? default)
                {
                    if (!Stitching.TryStitchAll(mesh, out var remainingOpen, out var stitchingFailure))
                        return BuildStitchingFailure(
                            building, surfaceOffsets, mesh, currentPhase.Value, stitchingFailure);
                    if (remainingOpen.Count != 0)
                        return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                            currentPhase, "open-boundaries-remain",
                            new QualityParameter("openHalfEdges", remainingOpen.Count.ToString(
                                System.Globalization.CultureInfo.InvariantCulture)));
                }
            }

            currentPhase = HealingPhase.SurfaceMerge;
            using (metrics?.Measure(HealingPhase.SurfaceMerge) ?? default)
                SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh, log);

            // Eigene Hauptphase: solid-weite Kantenvereinfachung mit gemeinsamer, transaktionaler
            // Neu-Triangulation aller an den entfernten Zwischenvertex angrenzenden Surfaces.
            currentPhase = HealingPhase.CollinearCleanup;
            using (metrics?.Measure(HealingPhase.CollinearCleanup) ?? default)
                if (!CollinearCleanup.TrySimplifySolidEdges(in precision, mesh, log))
                    return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                        currentPhase, "collinear-cleanup-failed");

            currentPhase = HealingPhase.CoordinateRepair;
            using (metrics?.Measure(HealingPhase.CoordinateRepair) ?? default)
                if (!CoordinateRepair.TryRecalculateMultiPlanePoints(in precision, mesh, log))
                    return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                        currentPhase, "coordinate-repair-failed");

#if DEBUG
            // Netz-Snapshot VOR dem Export -- nuetzlich, weil Export (Ring-Rekonstruktion) bei einem
            // Fehler kein BuildingPart liefert; der rohe Dreiecksexport funktioniert unabhaengig davon.
            mesh.WriteObj(building.GmlId, System.IO.Path.GetDirectoryName(Environment.ProcessPath), "mesh");
#endif

            currentPhase = HealingPhase.SurfaceExport;
            bool exported;
            BuildingPart[] healedBuildingParts;
            Export.SurfaceExport.SurfaceExportFailure exportFailure;
            using (metrics?.Measure(HealingPhase.SurfaceExport) ?? default)
                exported = Export.SurfaceExport.TryCreateHealedBuildingParts(
                    in precision, building, mesh, out healedBuildingParts,
                    out exportFailure, log);
            if (!exported)
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, exportFailure.Reason,
                    new QualityParameter("block", Invariant(exportFailure.Block)),
                    new QualityParameter("triangle", Invariant(exportFailure.Triangle)),
                    new QualityParameter("ring", Invariant(exportFailure.Ring)));
            if (healedBuildingParts.Length == 0)
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, "surface-export-empty");
            if (healedBuildingParts.Any(static part => !part.IsValid || !part.HasValidLayout()))
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, "surface-export-invalid");
#if DEBUG
            if (exported)
            {
                HealerDiagnostics.SolidsTotal += healedBuildingParts.Length;
                if (healedBuildingParts.Length > 1)
                    HealerDiagnostics.MultiSolidBuildingParts++;
            }
#endif

            // Läuft bewusst in JEDER Konfiguration (nicht mehr nur DEBUG, siehe CLAUDE.md/DevelopmentLog):
            // ein als erfolgreich gemeldetes BuildingPart muss auch im Produktionspfad (Release/ReadyToRun,
            // siehe doc/PerformanceBaseline.md) tatsächlich korrekt sein, nicht nur bei einem manuellen
            // DEBUG-Verifikationslauf.
            currentPhase = HealingPhase.SolidValidation;
            if (!Export.SolidValidation.TryValidate(in precision, healedBuildingParts, out var validationFailure))
            {
                var result = HealingResult.FailureForBuilding(building, HealingStatus.Failed, currentPhase,
                    validationFailure.Reason,
                    new QualityParameter("part", Invariant(validationFailure.PartIndex)),
                    new QualityParameter("surface", Invariant(validationFailure.SurfaceIndex)),
                    new QualityParameter("otherPart", Invariant(validationFailure.OtherPartIndex)));
                // Zusätzlich zum Wrapper das standardisierte Quality ADE-Issue (klassifizierter
                // Fehlercode + fallspezifische Parameter wie Kantenposition/Overlap-Muster).
                return validationFailure.AdeIssue is { } adeIssue
                    ? result.WithAdditionalIssues(adeIssue)
                    : result;
            }

            return HealingResult.Success(healedBuildingParts, BuildBuildingRepairs(building, mesh, log));
        }
        catch (Exception ex)
        {
            return HealingResult.FailureForBuilding(building, HealingStatus.Failed, currentPhase,
                "unexpected-exception",
                new QualityParameter("exceptionType", ex.GetType().FullName ?? ex.GetType().Name),
                new QualityParameter("message", ex.Message));
        }
    }

    private static string Invariant(int value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Übersetzt die Massenoperations-Zähler des <see cref="HealingLog"/>s in Building-weit
    /// aggregierte <see cref="RepairAction"/>s (Quality ADE Stufe B, Granularitätsregel siehe
    /// CLAUDE.md). Zusätzlich wird hier die Dedup-Lückenstatistik direkt aus der VertexMap bestimmt:
    /// gezählt werden nur Vertices, deren Mitgliedspunkte ECHTEN Abstand &gt; 0 haben (geschlossene
    /// Lücken) -- bitidentische Duplikate (normale Ring-Eckpunkte, jede Solid-Ecke liegt in 3+
    /// Flächenringen) sind strukturell und keine Reparatur.
    /// </summary>
    private static RepairAction[] BuildBuildingRepairs(
        Building building, Mesh.SolidMesh mesh, HealingLog log)
    {
        var target = new GeometryTarget(GeometryTargetKind.Building, building.GmlId);
        List<RepairAction> repairs = [];

        if (mesh.VertexMap is { } vertexMap)
        {
            int gapVertices = 0;
            double maxGapSquared = 0;
            var points = building.Points;
            for (int vertex = 0; vertex < vertexMap.VertexCount; vertex++)
            {
                var members = vertexMap.GetOriginalPoints(vertex);
                if (members.Length < 2)
                    continue;
                bool hasGap = false;
                var first = points[members[0]];
                for (int member = 1; member < members.Length; member++)
                {
                    var delta = points[members[member]] - first;
                    double distanceSquared = System.Runtime.Intrinsics.Vector256.Dot(delta, delta);
                    if (distanceSquared <= 0)
                        continue;
                    hasGap = true;
                    if (distanceSquared > maxGapSquared) maxGapSquared = distanceSquared;
                }
                if (hasGap) gapVertices++;
            }
            if (gapVertices > 0)
                repairs.Add(Aggregate(QualityCodes.BuildingPointsDeduplicated, target,
                    new QualityParameter("gapVertices", Invariant(gapVertices)),
                    new QualityParameter("maxDistance", Meters(Math.Sqrt(maxGapSquared)))));
        }

        if (log.BoundaryVerticesInserted > 0)
            repairs.Add(Aggregate(QualityCodes.BuildingBoundaryAligned, target,
                new QualityParameter("vertices", Invariant(log.BoundaryVerticesInserted))));
        if (log.HolesFilledViaPlane + log.HolesFilledViaEarClip > 0)
            repairs.Add(Aggregate(QualityCodes.BuildingHolesFilled, target,
                new QualityParameter("viaPlane", Invariant(log.HolesFilledViaPlane)),
                new QualityParameter("viaEarClip", Invariant(log.HolesFilledViaEarClip))));
        if (log.CollinearVerticesRemoved > 0)
            repairs.Add(Aggregate(QualityCodes.BuildingEdgesSimplified, target,
                new QualityParameter("vertices", Invariant(log.CollinearVerticesRemoved))));
        if (log.CoordinatesMoved > 0)
            repairs.Add(Aggregate(QualityCodes.BuildingCoordinatesSnapped, target,
                new QualityParameter("vertices", Invariant(log.CoordinatesMoved)),
                new QualityParameter("maxShift", Meters(log.MaxCoordinateShift))));
        return [.. repairs];

        static RepairAction Aggregate(
            string code, GeometryTarget target, params QualityParameter[] parameters)
            => new(code, RepairOutcome.Applied, QualityStage.Healing, target, [], parameters);

        static string Meters(double value)
            => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Gemeinsamer Fehleraufbau für beide <see cref="Healing.Stitching.TryStitchAll"/>-Aufrufstellen:
    /// generisches <c>GE_BP_HEALING_FAILED</c>-Wrapper-Issue (Phase + interner reason, wie bisher) plus
    /// -- wo eine standardisierte Entsprechung existiert -- ein zusätzliches Quality ADE-Issue:
    /// <c>orientation-conflict</c> (echter ungerader Paritätszyklus) wird als val3dity 307
    /// <see cref="QualityCodes.ShellPolygonWrongOrientation"/> mit den betroffenen Flächen-`GmlId`s
    /// klassifiziert, <c>ambiguous-edge-owners</c> als val3dity 303
    /// <see cref="QualityCodes.ShellNonManifoldEdge"/>.
    /// </summary>
    private static HealingResult BuildStitchingFailure(
        Building building, int[] surfaceOffsets, Mesh.SolidMesh mesh,
        HealingPhase phase, Healing.Stitching.StitchingFailure failure)
    {
        var conflictParameters =
            DescribeOrientationConflicts(building, surfaceOffsets, mesh, failure).ToArray();
        var result = HealingResult.FailureForBuilding(building, HealingStatus.Failed,
            phase, failure.Reason,
            [
                new QualityParameter("block", Invariant(failure.Block)),
                new QualityParameter("edge", Invariant(failure.Edge)),
                .. conflictParameters,
            ]);
        QualityIssue? adeIssue = failure.Reason switch
        {
            "orientation-conflict" => new QualityIssue(QualityCodes.ShellPolygonWrongOrientation,
                QualitySeverity.Error, QualityStage.Healing,
                new GeometryTarget(GeometryTargetKind.Building, building.GmlId), conflictParameters),
            "ambiguous-edge-owners" => new QualityIssue(QualityCodes.ShellNonManifoldEdge,
                QualitySeverity.Error, QualityStage.Healing,
                new GeometryTarget(GeometryTargetKind.Edge, building.GmlId, ElementIndex: failure.Edge),
                []),
            _ => null,
        };
        return adeIssue is null ? result : result.WithAdditionalIssues(adeIssue);
    }

    /// <summary>
    /// Baut aus <see cref="Healing.Stitching.StitchingFailure.OrientationConflicts"/> einen
    /// zusätzlichen, lesbaren <see cref="QualityParameter"/> mit den tatsächlichen CityGML-`GmlId`s
    /// der widersprüchlichen Flächenpaare (statt nur eines internen Blockindex) -- macht einen
    /// `orientation-conflict` direkt für gezielte Datenkorrektur auswertbar. Liefert eine leere Liste,
    /// wenn keine Konflikte vorliegen (z. B. bei jeder anderen Stitching-Fehlerursache).
    /// </summary>
    private static IEnumerable<QualityParameter> DescribeOrientationConflicts(
        Building building, int[] surfaceOffsets, Mesh.SolidMesh mesh,
        Healing.Stitching.StitchingFailure failure)
    {
        if (failure.OrientationConflicts is not { Count: > 0 } conflicts)
            yield break;

        string joined = string.Join(", ", conflicts.Select(pair =>
            $"{DescribeConflictBlock(building, surfaceOffsets, mesh, pair.BlockA)}" +
            $"<->{DescribeConflictBlock(building, surfaceOffsets, mesh, pair.BlockB)}"));
        yield return new QualityParameter("conflicts", joined);
    }

    private static string DescribeConflictBlock(
        Building building, int[] surfaceOffsets, Mesh.SolidMesh mesh, int blockIndex)
    {
        int sourceSurfaceIndex = mesh.Blocks[blockIndex].SourceSurfaceIndex;
        if (sourceSurfaceIndex < 0)
            return $"block{blockIndex}(synthetic)";
        if (!Building.TryResolveSurface(surfaceOffsets, sourceSurfaceIndex, out int partIndex, out int localIndex))
            return $"block{blockIndex}(unresolved)";
        var surfaces = building.BuildingParts[partIndex].Surfaces;
        return (uint)localIndex < (uint)surfaces.Length
            ? surfaces[localIndex].GmlId
            : $"block{blockIndex}(unresolved)";
    }

    /// <summary>Kompatibler bool-Adapter. Neue Aufrufer sollten <see cref="Heal"/> verwenden, damit
    /// die strukturierte Fehlerphase und die QualityIssues nicht verloren gehen.</summary>
    public static bool TryHeal(in Precision precision, Building building,
        out BuildingPart[] healedBuildingParts, HealingMetrics? metrics = null)
    {
        var result = Heal(in precision, building, metrics);
        healedBuildingParts = result.BuildingParts;
        return result.Succeeded;
    }
}

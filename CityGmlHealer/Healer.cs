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
///   normale Flaechen-Erzeugung behandelt; Typ/Ebene aus Nachbarn (Wall→Vertical, Ground→Horizontal,
///   Roof→General, sonst None). Ear-Clip nur fuer Roof/None.</item>
/// <item><see cref="SurfaceMerge"/>: koplanare, gestitchte Nachbarn verschmelzen nach gruppiertem
///   Plane-Fit. Kandidatenreihenfolge priorisiert None→Wall/Ground vor None→Roof und Wall-Wall vor
///   Roof-Roof. Synthetische Lochflaechen fallen beim Merge zugunsten der Original-Surface weg.</item>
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
    /// geltenden Alles-oder-nichts-Ausgabesemantik in <c>CityGmlHealerApp/Program.cs</c>.
    /// </summary>
    public static HealingResult Heal(
        in Precision precision, Building building, HealingMetrics? metrics = null)
    {
        foreach (var buildingPart in building.BuildingParts)
        {
            if (!buildingPart.IsValid)
                return HealingResult.FailureForBuilding(building, HealingStatus.InvalidInput, null,
                    HealingFailureReason.InputQualityInvalid,
                    new QualityParameter("part", buildingPart.PartGmlId ?? buildingPart.BuildingGmlId),
                    new QualityParameter("status", buildingPart.Quality.Status.ToString()));
            if (!buildingPart.HasValidLayout())
                return HealingResult.FailureForBuilding(building, HealingStatus.InvalidInput, null,
                    HealingFailureReason.InputLayoutInvalid,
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
            List<PreparedSurfaceUnit> preparedUnits;
            using (EnterPhase(HealingPhase.InitialGeometry, metrics, ref currentPhase))
                prepared = InitialGeometry.TryPrepare( in precision, building, mesh, out preparedUnits);
            if (!prepared)
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, HealingFailureReason.InitialGeometryFailed);

            bool ingested;
            PreparedSurfaceUnit? failedUnit;
            SurfaceIngestFailure ingestFailure;
            using (EnterPhase(HealingPhase.SurfaceIngest, metrics, ref currentPhase))
                ingested = SurfaceIngest.TryIngestAll(
                    in precision, mesh, building, preparedUnits,
                    out failedUnit, out ingestFailure);
            if (!ingested)
            {
                var failed = failedUnit!;
                Building.TryResolveSurface(surfaceOffsets, failed.SourceSurfaceIndex,
                    out int failedPartIndex, out int failedLocalSurfaceIndex);
                var failedSurfaceGmlId = "unknown";
                if ((uint)failedPartIndex < (uint)building.BuildingParts.Length)
                {
                    var failedSurfaces = building.BuildingParts[failedPartIndex].Surfaces;
                    if ((uint)failedLocalSurfaceIndex < (uint)failedSurfaces.Length)
                        failedSurfaceGmlId = failedSurfaces[failedLocalSurfaceIndex].GmlId;
                }
                var details = new List<QualityParameter>(5);
                details.Add(new QualityParameter("geometryIndex", failed.SourceGeometryIndex.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));
                details.Add(new QualityParameter("posListIndex", failed.SourcePosListIndex.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));
                if (ingestFailure.ElementIndex >= 0)
                    details.Add(new QualityParameter("elementIndex",
                        ingestFailure.ElementIndex.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)));
                if (ingestFailure.VertexA.Value >= 0)
                    details.Add(new QualityParameter("vertexA", ingestFailure.VertexA.Value.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)));
                if (ingestFailure.VertexB.Value >= 0)
                    details.Add(new QualityParameter("vertexB", ingestFailure.VertexB.Value.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)));
                return HealingResult.FailureForBuildingAt(building, HealingStatus.Failed,
                    HealingPhase.SurfaceIngest, ingestFailure.Reason,
                    new GeometryTarget(GeometryTargetKind.Surface, failedSurfaceGmlId,
                        SurfaceIndex: failedLocalSurfaceIndex), [.. details]);
            }

            List<Mesh.HalfEdgeId> openHalfEdges = [];
            bool boundariesAligned = false;
            using (EnterPhase(HealingPhase.StitchingAndBoundaryAlignment, metrics, ref currentPhase))
            {
                for (int guard = 0; guard < 16; guard++)
                {
                    if (!Stitching.TryStitchAll(mesh, out openHalfEdges, out var stitchingFailure))
                        return BuildStitchingFailure(
                            building, surfaceOffsets, mesh, currentPhase.Value, stitchingFailure);
                    if (!HoleClosing.TryAlignOpenBoundaries(
                        in precision, mesh, openHalfEdges, log, out bool alignChanged,
                        out var alignmentFailure))
                        return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                            currentPhase, alignmentFailure.Reason,
                            new QualityParameter("iteration", Invariant(guard)),
                            new QualityParameter("block", Invariant(alignmentFailure.Block.Value)),
                            new QualityParameter("edge", Invariant(alignmentFailure.Edge.Value)),
                            new QualityParameter("vertex", Invariant(alignmentFailure.Vertex.Value)));

                    // Erst NACH einem stabilen Boundary-Alignment prüfen (siehe CoplanarUnion-
                    // Typ-Doku): Randvertexmengen sind vor Abschluss der kollinearen
                    // Randvereinheitlichung noch nicht final, ComponentId steht erst nach dem
                    // TryStitchAll-Aufruf oben fest.
                    bool duplicatesRemoved = false;
                    if (!alignChanged)
                    {
                        CoplanarUnion.TryUnionOpenBoundaryGroups(
                            in precision, mesh, openHalfEdges, log,
                            out duplicatesRemoved, out bool meshTouched);
                        // Root-Cause-Fund (siehe doc/DevelopmentLog.md): SELBST ein am Ende
                        // fehlgeschlagener (aber sauber zurückgerollter) Union-VERSUCH löscht und baut
                        // blockA/blockB über den gemeinsamen, mesh-weiten Dreiecks-Slot-Pool neu auf
                        // (Root-Cause der Steiner-Split-Korruption, siehe CoplanarUnion-Kommentar) --
                        // die alten Halbkanten-Indizes in `openHalfEdges` von OBEN in dieser Iteration
                        // können danach auf zwischenzeitlich freigegebene/wiederverwendete Slots
                        // zeigen, selbst wenn logisch nichts "behoben" wurde (`duplicatesRemoved=false`).
                        // Ein direkter erneuter Stitch-Aufruf hält `openHalfEdges` aktuell, bevor sie
                        // unten für den Abbruch-Check oder HoleClosing verwendet wird -- aber NUR wenn
                        // `meshTouched`, sonst wäre der zweite Aufruf unnötig: ein Gebäude ohne jeden
                        // Union-Versuch zeigte trotzdem eine neue Regression, weil der zweite,
                        // eigentlich überflüssige TryStitchAll-Aufruf auf einem bereits stabilen Mesh
                        // selbst verhaltensändernd war (siehe doc/DevelopmentLog.md).
                        if (meshTouched
                            && !Stitching.TryStitchAll(mesh, out openHalfEdges, out var refreshFailure))
                            return BuildStitchingFailure(
                                building, surfaceOffsets, mesh, currentPhase.Value, refreshFailure);
                    }

                    if (!alignChanged && !duplicatesRemoved)
                    {
                        boundariesAligned = true;
                        break;
                    }
                }
            }
            if (!boundariesAligned)
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, HealingFailureReason.BoundaryAlignmentIterationLimit,
                    new QualityParameter("limit", "16"));

            using (EnterPhase(HealingPhase.HoleClosing, metrics, ref currentPhase))
                if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges, log))
                    return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                        currentPhase, HealingFailureReason.HoleClosingFailed,
                        [
                            new QualityParameter("openHalfEdges", Invariant(openHalfEdges.Count)),
                            .. DescribeResidualOpenEdges(building, surfaceOffsets, mesh, openHalfEdges),
                        ]);

            // Neue Lochflächen (eine plane Surface oder mehrere Ear-Clipping-Dreiecke) werden erst
            // durch diesen vollständigen Durchlauf orientiert und ihrer Solid-Komponente zugeordnet.
            if (openHalfEdges.Count > 0)
            {
                using (EnterPhase(HealingPhase.Restitching, metrics, ref currentPhase))
                {
                    List<Mesh.HalfEdgeId> remainingOpen = [];
                    // Derselbe Digon-/Überlappungs-Restfall wie im Boundary-Alignment-Guard-Loop oben
                    // kann auch ZWISCHEN einer echten Fläche und ihrem EIGENEN, gerade erst von
                    // HoleClosing erzeugten synthetischen Patch auftreten (siehe CoplanarUnion-
                    // Typ-Doku) -- deshalb dieselbe Erkennung erneut, bevor endgültig aufgegeben wird.
                    // Root-Cause-Fund (siehe doc/DevelopmentLog.md): ein per Containment entfernter
                    // SYNTHETISCHER Patch (die entfernte Fläche war vollständig durch eine bereits
                    // bestehende reale Nachbarfläche abgedeckt, der Patch also selbst redundant) öffnet
                    // dieselbe Randkante erneut, die HoleClosing damit ursprünglich geschlossen hatte --
                    // deshalb EIN erneuter HoleClosing-Versuch, bevor endgültig aufgegeben wird.
                    // HÖCHSTENS EINMAL (nicht je Guard-Iteration!): ein zweiter Beleg zeigte eine
                    // katastrophale Kaskade -- eine Fläche, deren Loch nicht wirklich sauber schließbar
                    // ist, erzeugt bei jedem erneuten Versuch weitere, selbst wieder offene
                    // Ear-Clipping-Splitter, die ihrerseits als "enthalten" erkannt und entfernt werden,
                    // wieder ein Loch öffnen usw. -- bei einem realen DDn-Gebäude liefen so über 4000
                    // synthetische Blöcke auf, bevor das (durch `guard<16` zwar bounded, aber je
                    // Iteration immer teurere) Limit griff. Mit genau EINEM Versuch ist die Gesamtzahl
                    // neuer Patches auf die Größenordnung des ursprünglichen Pipeline-Verhaltens
                    // begrenzt (HoleClosing lief vorher ohnehin schon einmal vor diesem Block).
                    bool holeClosingRetryUsed = false;
                    for (int guard = 0; guard < 16; guard++)
                    {
                        if (!Stitching.TryStitchAll(mesh, out remainingOpen, out var stitchingFailure))
                            return BuildStitchingFailure(
                                building, surfaceOffsets, mesh, currentPhase.Value, stitchingFailure);
                        if (remainingOpen.Count == 0)
                            break;
                        CoplanarUnion.TryUnionOpenBoundaryGroups(
                            in precision, mesh, remainingOpen, log,
                            out bool duplicatesRemoved, out bool meshTouched);
                        if (duplicatesRemoved)
                            continue;
                        // Root-Cause-Fund (siehe oben am ersten CoplanarUnion-Aufruf sowie
                        // doc/DevelopmentLog.md): SELBST ein fehlgeschlagener Union-VERSUCH macht
                        // `remainingOpen` von OBEN potenziell ungültig (mesh-weite Dreiecks-Slot-
                        // Wiederverwendung bei blockA/blockB-Wiederaufbau) -- vor der Verwendung unten
                        // (HoleClosing-Aufruf oder DescribeResidualOpenEdges) neu abfragen, sonst drohen
                        // tote Halbkanten-Indizes. NUR wenn `meshTouched`, sonst unnötig (siehe
                        // Kommentar am ersten Aufruf oben).
                        if (meshTouched)
                        {
                            if (!Stitching.TryStitchAll(mesh, out remainingOpen, out var refreshFailure))
                                return BuildStitchingFailure(
                                    building, surfaceOffsets, mesh, currentPhase.Value, refreshFailure);
                            if (remainingOpen.Count == 0)
                                break;
                        }
                        if (holeClosingRetryUsed)
                            break;
                        holeClosingRetryUsed = true;
                        if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, remainingOpen, log))
                            break;
                    }
                    if (remainingOpen.Count != 0)
                        return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                            currentPhase, HealingFailureReason.OpenBoundariesRemain,
                            [
                                new QualityParameter("openHalfEdges", Invariant(remainingOpen.Count)),
                                .. DescribeResidualOpenEdges(building, surfaceOffsets, mesh, remainingOpen),
                            ]);
                }
            }

            using (EnterPhase(HealingPhase.SurfaceMerge, metrics, ref currentPhase))
                while (true)
                {
                    int interiorRingCountBefore = mesh.Blocks.Sum(
                        static block => block.InteriorBoundaryRingStarts.Count);
                    SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh, log);
                    int absorbed = SurfaceMerge.AbsorbTouchingInteriors(in precision, mesh, log);
                    if (absorbed == 0)
                        break;
                    int interiorRingCountAfter = mesh.Blocks.Sum(
                        static block => block.InteriorBoundaryRingStarts.Count);
                    if (interiorRingCountAfter >= interiorRingCountBefore)
                        break;
                    Stitching.TryStitchAll(mesh, out List<Mesh.HalfEdgeId> remainingOpen, out var refreshFailure);
                    if (remainingOpen.Count == 0)
                        continue;
                    HoleClosing.TryAlignOpenBoundaries(in precision, mesh, remainingOpen, log, out bool alignmentChanged, out var alignmentFailure);
                    if (!alignmentChanged)
                        continue;
                    Stitching.TryStitchAll(mesh, out remainingOpen, out refreshFailure);
                }
                
            // Eigene Hauptphase: solid-weite Kantenvereinfachung mit gemeinsamer, transaktionaler
            // Neu-Triangulation aller an den entfernten Zwischenvertex angrenzenden Surfaces.
            using (EnterPhase(HealingPhase.CollinearCleanup, metrics, ref currentPhase))
                if (!CollinearCleanup.TrySimplifySolidEdges(
                    in precision, mesh, log, out var collinearOpenEdges, out var collinearFailure))
                    return BuildCollinearCleanupFailure(
                        building, surfaceOffsets, mesh, currentPhase.Value,
                        collinearOpenEdges, collinearFailure);

            using (EnterPhase(HealingPhase.CoordinateRepair, metrics, ref currentPhase))
                if (!CoordinateRepair.TryRecalculateMultiPlanePoints(in precision, mesh, log))
                    return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                        currentPhase, HealingFailureReason.CoordinateRepairFailed);

            // embedded-appendage: Schornstein/Turm im Träger — nach CR, vor Export.
            using (EnterPhase(HealingPhase.EmbeddedAppendageMerge, metrics, ref currentPhase))
                _ = EmbeddedAppendageMerge.TryMergeAll(in precision, mesh, log);

#if DEBUG
            // Netz-Snapshot VOR dem Export -- nuetzlich, weil Export (Ring-Rekonstruktion) bei einem
            // Fehler kein BuildingPart liefert; der rohe Dreiecksexport funktioniert unabhaengig davon.
            mesh.WriteObj(building.GmlId, System.IO.Path.GetDirectoryName(Environment.ProcessPath), "mesh");
#endif

            bool exported;
            BuildingPart[] healedBuildingParts;
            Export.SurfaceExport.SurfaceExportFailure exportFailure;
            using (EnterPhase(HealingPhase.SurfaceExport, metrics, ref currentPhase))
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
                    currentPhase, HealingFailureReason.SurfaceExportEmpty);
            if (healedBuildingParts.Any(static part => !part.IsValid || !part.HasValidLayout()))
                return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
                    currentPhase, HealingFailureReason.SurfaceExportInvalid);

            // Läuft bewusst in JEDER Konfiguration, nicht nur im DEBUG-Build:
            // ein als erfolgreich gemeldetes BuildingPart muss auch im Produktionspfad (Release/ReadyToRun,
            // siehe doc/PerformanceBaseline.md) tatsächlich korrekt sein, nicht nur bei einem manuellen
            // DEBUG-Verifikationslauf.
            bool validated;
            Export.SolidValidation.SolidValidationFailure validationFailure;
            using (EnterPhase(HealingPhase.SolidValidation, metrics, ref currentPhase))
                validated = Export.SolidValidation.TryValidate(
                    in precision, healedBuildingParts, out validationFailure);
            if (!validated)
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

            return HealingResult.Success(healedBuildingParts, BuildBuildingRepairs(building, mesh, log), log);
        }
        catch (Exception ex)
        {
            return HealingResult.FailureForBuilding(building, HealingStatus.Failed, currentPhase,
                HealingFailureReason.UnexpectedException,
                new QualityParameter("exceptionType", ex.GetType().FullName ?? ex.GetType().Name),
                new QualityParameter("message", ex.Message));
        }
    }

    /// <summary>
    /// Betritt eine Pipelinephase: setzt den für die Fehlerdiagnose mitgeführten
    /// <paramref name="currentPhase"/> UND startet die Messung -- beides aus EINEM Phasenargument.
    /// Zuvor stand der Phasenname doppelt (einmal in der Zuweisung, einmal im
    /// <see cref="HealingMetrics.Measure"/>-Aufruf) und beide mussten von Hand übereinstimmen; genau
    /// dabei war die Messung für <see cref="HealingPhase.SolidValidation"/> schlicht vergessen worden
    /// (die Phase existierte im Enum, wurde aber nie gemessen und in <c>--metrics</c> konstant mit 0
    /// ausgewiesen). Mit einem einzigen Argument kann diese Art Abweichung nicht mehr entstehen.
    ///
    /// Ohne <paramref name="metrics"/> liefert die Methode ein <c>default</c>-<see cref="HealingMetrics.Scope"/>,
    /// dessen <c>Dispose</c> dank Null-Owner ein No-Op ist -- der Messpfad kostet dann nichts.
    /// </summary>
    private static HealingMetrics.Scope EnterPhase(
        HealingPhase phase,
        HealingMetrics? metrics,
        [System.Diagnostics.CodeAnalysis.NotNull] ref HealingPhase? currentPhase)
    {
        currentPhase = phase;
        return metrics?.Measure(phase) ?? default;
    }

    private static string Invariant(int value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Übersetzt die Massenoperations-Zähler des <see cref="HealingLog"/>s in Building-weit
    /// aggregierte <see cref="RepairAction"/>s (Quality ADE Stufe B, Granularitätsregel siehe
    /// README.md, "Ausgabe"). Die Dedup-Lückenstatistik (Vertices mit Mitgliedspunkten ECHTEN Abstands > 0 --
    /// bitidentische Duplikate wie normale Ring-Eckpunkte sind strukturell und keine Reparatur) wird
    /// NICHT hier neu berechnet, sondern kommt direkt aus <see cref="VertexMap.GapVertexCount"/>/
    /// <see cref="VertexMap.MaxGapDistance"/> -- <see cref="Deduplication.TryCreateMapping"/> kennt
    /// diese Distanzen aus der ohnehin stattfindenden Clusterbildung bereits, ein zweiter Durchlauf
    /// über alle Vertex-Mitgliedspunkte wäre redundant.
    /// </summary>
    private static RepairAction[] BuildBuildingRepairs(
        Building building, Mesh.SolidMesh mesh, HealingLog log)
    {
        var target = new GeometryTarget(GeometryTargetKind.Building, building.GmlId);
        List<RepairAction> repairs = [];

        if (mesh.VertexMap is { GapVertexCount: > 0 } vertexMap)
            repairs.Add(Aggregate(QualityCodes.BuildingPointsDeduplicated, target,
                new QualityParameter("gapVertices", Invariant(vertexMap.GapVertexCount)),
                new QualityParameter("maxDistance", Meters(vertexMap.MaxGapDistance))));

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
        // Ausnahme-Aggregat: Wall-Plane-Splits (Detail pro Surface als RE_S_WALL_PLANE_SPLIT).
        if (log.WallPlaneSplits.Count > 0)
        {
            double maxRes = 0;
            int patches = 0;
            foreach (var (_, patchCount, residual) in log.WallPlaneSplits)
            {
                patches += patchCount;
                if (residual > maxRes)
                    maxRes = residual;
            }
            repairs.Add(Aggregate(QualityCodes.SurfaceWallPlaneSplit, target,
                new QualityParameter("reason", "nonplanar-exception"),
                new QualityParameter("walls", Invariant(log.WallPlaneSplits.Count)),
                new QualityParameter("patches", Invariant(patches)),
                new QualityParameter("maxResidual", Meters(maxRes))));
        }
        if (log.EmbeddedAppendagesMerged > 0)
            repairs.Add(Aggregate(QualityCodes.BuildingEmbeddedAppendageMerged, target,
                new QualityParameter("count", Invariant(log.EmbeddedAppendagesMerged)),
                new QualityParameter("method", "roof-cut")));
        if (log.EmbeddedAppendagesRemoved > 0)
            repairs.Add(Aggregate(QualityCodes.BuildingEmbeddedAppendageRemoved, target,
                new QualityParameter("count", Invariant(log.EmbeddedAppendagesRemoved)),
                new QualityParameter("method", "delete-hidden")));
        return [.. repairs];

        static RepairAction Aggregate(
            string code, GeometryTarget target, params QualityParameter[] parameters)
            => new(code, RepairOutcome.Applied, QualityStage.Healing, target, [], parameters);

        static string Meters(double value)
            => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Gemeinsamer Fehleraufbau für beide <see cref="Healing.Stitching.TryStitchAll"/>-Aufrufstellen:
    /// generisches <c>GE_BP_HEALING_FAILED</c>-Wrapper-Issue (Phase + interner reason) plus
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
                new QualityParameter("block", Invariant(failure.Block.Value)),
                new QualityParameter("edge", Invariant(failure.Edge.Value)),
                .. conflictParameters,
            ]);
        QualityIssue? adeIssue = failure.Reason switch
        {
            HealingFailureReason.OrientationConflict => new QualityIssue(QualityCodes.ShellPolygonWrongOrientation,
                QualitySeverity.Error, QualityStage.Healing,
                new GeometryTarget(GeometryTargetKind.Building, building.GmlId), conflictParameters),
            HealingFailureReason.AmbiguousEdgeOwners => new QualityIssue(QualityCodes.ShellNonManifoldEdge,
                QualitySeverity.Error, QualityStage.Healing,
                new GeometryTarget(GeometryTargetKind.Edge, building.GmlId, ElementIndex: failure.Edge.Value),
                []),
            _ => null,
        };
        return adeIssue is null ? result : result.WithAdditionalIssues(adeIssue);
    }

    /// <summary>
    /// <c>CollinearCleanup</c>s Endvalidierung ruft nach jeder Entfernung ein volles
    /// <see cref="Stitching.TryStitchAll"/> auf; ein Fehlschlag hat zwei fachlich unterschiedliche
    /// Ursachen, die deshalb getrennt und mit Parametern gemeldet werden statt als kontextloses
    /// <c>collinear-cleanup-failed</c> (Root-Cause-Untersuchung an realen <c>DDn</c>-Gebäuden,
    /// 18. Juli 2026): (a) <see cref="Healing.Stitching.StitchingFailure.Reason"/> ist gesetzt -- die lokale
    /// Neu-Triangulation der von einer Vertex-Entfernung betroffenen Surfaces hat denselben
    /// echten <c>orientation-conflict</c>/<c>ambiguous-edge-owners</c>-Defekt sichtbar gemacht, den
    /// <see cref="BuildStitchingFailure"/> auch bei einem regulären Stitching-Fehlschlag meldet --
    /// wird deshalb identisch behandelt. (b) <c>TryStitchAll</c> selbst gelingt, liefert aber
    /// verbleibende offene Halbkanten -- ein Restfall des in <see cref="Healing.Stitching"/>
    /// dokumentierten Party-Wall-Musters: zwei koplanare, von <see cref="Healing.Stitching"/>s
    /// <c>CanPair</c> korrekt als Deckungsgleich abgelehnte Flächen bilden eine entartete
    /// 2-Vertex-Randschleife, die <see cref="Healing.HoleClosing"/> (hier nicht erneut aufgerufen)
    /// prinzipiell nicht als Fläche füllen könnte -- anders als beim eigentlichen Party-Wall-Fall
    /// liegen beide Eigentümer aber bereits in DERSELBEN Solid-Komponente, was auf eine echte
    /// doppelt vorhandene Fläche in den Rohdaten hindeutet statt auf zwei bewusst getrennt zu
    /// haltende Solids. Absichtlich KEIN automatischer Fix (Party-Wall-Fall):
    /// beide Seiten stillschweigend zu verbinden würde die vermutlich doppelte Fläche als
    /// vollständig geheilt melden, obwohl sie weiterhin doppelt im exportierten Solid vorläge --
    /// Solid-Validierungs-Invariante 5 prüft nur Überlappungen ZWISCHEN Komponenten, keine
    /// Selbstüberdeckung innerhalb einer bereits vereinigten Komponente, ein solcher Fehler bliebe
    /// also unbemerkt.
    /// </summary>
    private static HealingResult BuildCollinearCleanupFailure(
        Building building, int[] surfaceOffsets, Mesh.SolidMesh mesh,
        HealingPhase phase, List<Mesh.HalfEdgeId> openHalfEdges, Healing.Stitching.StitchingFailure failure)
    {
        if (failure.Reason != HealingFailureReason.None)
            return BuildStitchingFailure(building, surfaceOffsets, mesh, phase, failure);

        return HealingResult.FailureForBuilding(building, HealingStatus.Failed,
            phase, HealingFailureReason.CollinearCleanupResidualBoundary,
            [
                new QualityParameter("openHalfEdges", Invariant(openHalfEdges.Count)),
                .. DescribeResidualOpenEdges(building, surfaceOffsets, mesh, openHalfEdges),
            ]);
    }

    /// <summary>
    /// Beschreibt verbleibende offene Halbkanten für die Diagnose (statt nur ihrer Anzahl): je
    /// betroffener Fläche deren `GmlId` sowie Ursprungs-/Zielvertex der Kante. Verwendet von
    /// <c>hole-closing-failed</c> und <see cref="BuildCollinearCleanupFailure"/>s
    /// <c>collinear-cleanup-residual-boundary</c> -- beide können denselben entarteten
    /// 2-Vertex-Digon-Restfall zweier korrekt als deckungsgleich abgelehnter Flächen zeigen
    /// (siehe <see cref="BuildCollinearCleanupFailure"/>-Doku).
    /// </summary>
    private static IEnumerable<QualityParameter> DescribeResidualOpenEdges(
        Building building, int[] surfaceOffsets, Mesh.SolidMesh mesh, List<Mesh.HalfEdgeId> openHalfEdges)
    {
        for (int i = 0; i < openHalfEdges.Count; i++)
        {
            var edge = openHalfEdges[i];
            int blockIndex = mesh.TriSurface[Mesh.SolidMesh.TriangleOf(edge)];
            yield return new QualityParameter($"edge{i}",
                $"{DescribeConflictBlock(building, surfaceOffsets, mesh, blockIndex)}:" +
                $"{mesh.OriginVertex(edge)}->{mesh.DestVertex(edge)}");
        }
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

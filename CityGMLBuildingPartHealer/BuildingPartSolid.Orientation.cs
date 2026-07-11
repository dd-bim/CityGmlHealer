using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{
    #region Find Holes

    /// <summary>
    /// Fügt die einzeln aufgebauten Surface-Contouren zu einem zusammenhängenden, korrekt
    /// orientierten Solid zusammen. Ablauf: (1) kollineare Randpunkte zwischen ALLEN teilnehmenden
    /// Flächen synchronisieren (<see cref="SynchronizeCollinearPoints"/>) — Vorbedingung dafür, dass
    /// ein gemeinsamer physischer Rand auf beiden Seiten in dieselben Teilkanten zerfällt; (2) eine
    /// Halbkantenstruktur aus den gemeinsamen Kanten aufbauen und deren Orientierung per
    /// BFS-Paritätspropagation konsistent festlegen
    /// (<see cref="TryBuildAdjacencyAndOrientViaMesh"/>, Design Break M4 — ersetzt die frühere
    /// dictionary-basierte Adjazenz/Propagation, die wiederum einen noch früheren gierigen,
    /// sequenziellen Walk ersetzt hatte, dessen Ergebnis von der Aufzählungsreihenfolge eines
    /// <c>HashSet&lt;OrientedEdge&gt;</c> abhing); (3) aus dem finalen, konsistent orientierten
    /// Zustand einmalig die offene Randkantenmenge aufbauen. Übrig bleibende, nicht gematchte
    /// Randkanten werden über <see cref="RingFinder.TryExtractSafeRings"/> zu Ringen
    /// zusammengesetzt und entweder bestehenden Surfaces zugeordnet oder als neue Roof-Surfaces
    /// (echte Löcher) angelegt. Befüllt außerdem <see cref="PointSurfaces"/> (welche Surfaces an
    /// welchem Vertex zusammentreffen), die Grundlage für <see cref="RecalculatePoints"/>.
    /// </summary>
    private bool FindHolesAndOrientSurfaces()
    {
        var grounds = new BitSet();
        var walls = new BitSet();
        var roofs = new BitSet();
        for (int i = 0; i < SurfaceTypes.Count; i++)
        {
            if (SurfaceErrors[i] != SurfaceError.None)
                continue;

            if (SurfaceContours[i].IsInValid)
            {
                SurfaceErrors[i] = SurfaceError.InvalidTopology;
                continue;
            }

            switch (SurfaceTypes[i])
            {
                case SurfaceType.Ground:
                    grounds.Add(i);
                    break;
                case SurfaceType.Wall:
                    walls.Add(i);
                    break;
                case SurfaceType.Roof:
                    roofs.Add(i);
                    break;
            }
        }

        if (grounds.Count == 0 || walls.Count < 3 || roofs.Count == 0)
        {
#if DEBUG
            Diagnostics.PreCheck++;
#endif
            return false;
        }

        var pointSpan = CollectionsMarshal.AsSpan(Points);

        var participants = new BitSet();
        participants.UnionWith(grounds);
        participants.UnionWith(walls);
        participants.UnionWith(roofs);

        SynchronizeCollinearPoints(participants, pointSpan);

        // Non-Manifold-Kanten, die nur durch überschüssige Kollinearpunkt-Propagation entstanden
        // sind (SynchronizeCollinearPoints trägt einen Punkt auch dort nach, wo er zufällig
        // innerhalb der Punkttoleranz auf einer fremden, eigentlich unbeteiligten Kante liegt),
        // auflösen, BEVOR TryBuildAdjacency prüft. Rein additiv/opportunistisch: bleibt eine Kante
        // dennoch bei >2 Ownern, greift unten exakt der bisherige Fehlerpfad.
        TryResolveRedundantSyntheticEdges(participants);

        // Kurze Non-Manifold-Kanten (>2 Owner, kein koplanares Paar, Länge < PinchEdgeThreshold)
        // kollabieren: typisch Digitalisierungsrauschen an einer Gebäudeecke (derselbe physische
        // Eckpunkt zweimal mit wenigen Zentimetern Abstand erfasst), keine echte First-/Grat-Situation.
        // Rein additiv/opportunistisch, gleiches Sicherheitsnetz-Prinzip wie oben.
        TryCollapseShortPinchEdges(participants);

        // Lange Non-Manifold-Kanten (First/Grat zweier Dachflächen trifft eine Wand-Traufe über
        // einen ganzen Kanten-Lauf statt nur in einem Punkt) per 3-Ebenen-Schnittpunkt auflösen.
        // Rein additiv/opportunistisch, gleiches Sicherheitsnetz-Prinzip wie oben.
        TryResolveLongPinchEdges(participants);

        // D7: PropagationConflict ist derselbe Fehler wie D2 (überschüssige Kollinearpunkt-
        // Propagation), nur eine Stufe später sichtbar — hier bleibt die Kante ein unauffälliges
        // 2-Owner-Paar (falsche statt fehlender Zuordnung), beim Adjazenz-Aufbau nicht erkennbar.
        // Fixpunkt-Retry: bei einem PropagationConflict den synthetischen Endpunkt der konkret
        // geteilten Kante zurücknehmen (TryResolvePropagationConflict) und die Adjazenz komplett
        // neu aufbauen, bis entweder Erfolg eintritt oder kein synthetischer Endpunkt mehr gefunden
        // wird (Sicherheitsnetz — dann greift der bisherige Fehlerpfad unverändert).
        int propagationGuard = participants.Count + 4;
        int conflictA, conflictB;
        Topology2D.Indexed.GlobalTriangleMesh? mesh;
        bool[] flipOf;
        while (true)
        {
            if (TryBuildAdjacencyAndOrientViaMesh(participants, grounds, out conflictA, out conflictB, out bool isNonManifold, out mesh, out flipOf))
                break;

            if (isNonManifold)
            {
#if DEBUG
                Diagnostics.AdjacencyConflict++;
                ClassifyNonManifoldEdges(participants);
#endif
                SurfaceErrors[conflictA] |= SurfaceError.InvalidTopology;
                SurfaceErrors[conflictB] |= SurfaceError.InvalidTopology;
                return false;
            }

            if (propagationGuard-- <= 0 || !TryResolvePropagationConflict(conflictA, conflictB))
            {
#if DEBUG
                Diagnostics.PropagationConflict++;
#endif
                SurfaceErrors[conflictA] |= SurfaceError.InvalidTopology;
                SurfaceErrors[conflictB] |= SurfaceError.InvalidTopology;
                return false;
            }
#if DEBUG
            Diagnostics.PropagationConflictResolved++;
#endif
        }

        // Offene Randkantenmenge + PointSurfaces direkt aus dem bereits gebauten HalfEdgeMesh
        // ableiten (Design Break M5) — statt eines erneuten Scans über SurfaceContours[s].Edges.
        // Das Mesh wurde VOR Anwendung von flipOf gebaut (Adjazenz/Twins sind flip-invariant), die
        // Richtung einer offenen Kante hängt aber von flipOf[Surface(he)] ab, s. u. Die offene
        // Randkantenmenge lebt seit Design Break Schritt 7 in einem gemeinsamen BoundaryGraph statt
        // einem losen Dictionary — D3 (TrySeparatePinchLoops) und RingFinder lesen/mutieren
        // denselben Graphen direkt, statt je eigenständig ihre Adjazenz neu aufzubauen.
        var boundary = new BoundaryGraph();
        var usedVertices = new BitSet[VertexCount];
        for (int i = 0; i < usedVertices.Length; i++)
        {
            usedVertices[i] = new BitSet();
        }

        for (int he = 0; he < mesh!.HalfEdgeCount; he++)
        {
            int twin = mesh.Twin(he);
            int src = mesh.Origin(he);
            int tgt = mesh.Origin(mesh.Next(he));
            if (twin >= 0)
            {
                int s = mesh.Surface(he);
                int otherSurface = mesh.Surface(twin);
                usedVertices[src].Add(s);
                usedVertices[src].Add(otherSurface);
                usedVertices[tgt].Add(s);
                usedVertices[tgt].Add(otherSurface);
                continue;
            }

            int surface = mesh.Surface(he);
            if (flipOf[surface])
                (src, tgt) = (tgt, src);
            boundary.Add(src, tgt, surface);
        }

        PointSurfaces.AddRange(usedVertices);

#if DEBUG
        CrossCheckIndependentBoundaryAggregate(participants, boundary.Count);
#endif

        if (boundary.Count == 0)
        {
            // All edges are connected, so the mesh is closed
            return true;
        }

        // Design Break „Triangulations-Endspiel" T5d: Snapshot der ROHEN offenen Randkantenmenge VOR
        // D3 (Pinch-Trennung) und RingFinder — produktive Migration des Ring-Zuordnungsfalls (siehe
        // TryResolveBoundaryComponentsAgainstExistingSurfaces). Bei jedem Fehlschlag bleiben die
        // betroffenen Kanten unangetastet in `boundary` und durchlaufen den unveränderten
        // D3+RingFinder+T3-Pfad als Sicherheitsnetz.
        var boundarySnapshot = new List<OrientedEdge>(boundary.Entries.Keys);
        TryResolveBoundaryComponentsAgainstExistingSurfaces(boundarySnapshot, participants, pointSpan, boundary);

        if (boundary.Count == 0)
        {
            // T5d hat bereits alle offenen Randkanten aufgelöst
            return true;
        }

#if DEBUG
        // Design Break „Triangulations-Endspiel" T6a: Baseline VOR D3/RingFinder/T3/T4 -- jede Surface
        // mit Index >= dieser Baseline wird ausschließlich vom T4-Neue-Surface-Block weiter unten in
        // DIESEM Aufruf angelegt (einzige Stelle in dieser Methode, die SurfaceContours erweitert).
        // Grundlage für den T6a-Cross-Check, der den Komponenten-basierten Neue-Surface-Ansatz gegen
        // das tatsächliche, produktive D3+RingFinder+T4-Ergebnis vergleicht.
        int t6NewSurfaceIndexBaseline = SurfaceContours.Count;
#endif

#if DEBUG
        // Design Break „Triangulations-Endspiel" T6c: A/B-Messung, ob D3 (TrySeparatePinchLoops) für
        // RingFinder nach T5d überhaupt noch notwendig ist -- Klon des Boundary-Zustands VOR D3 bauen,
        // RingFinder DIREKT (ohne D3) darauf laufen lassen, Ergebnis unten mit dem produktiven (MIT D3)
        // Ergebnis vergleichen. Rein additiv/lesend (eigener Klon, keine Auswirkung auf `boundary`).
        var t6cCloneBoundary = new BoundaryGraph();
        foreach (var (edge, surface) in boundary.Entries)
            t6cCloneBoundary.Add(edge.Source, edge.Target, surface);
        bool t6cCloneRingFinderOk = RingFinder.TryExtractSafeRings(t6cCloneBoundary, out _);
        bool t6cCloneFullyResolved = t6cCloneRingFinderOk && t6cCloneBoundary.Count == 0;
#endif

        // Vertex-Pinches (Grad > 2: mehrere sonst getrennte Randschleifen berühren sich im selben
        // Punkt, z. B. eine Dachgaube, die nur an ihren Eckpunkten die Hauptdachfläche berührt)
        // auflösen, BEVOR RingFinder sie mangels eindeutiger Fortsetzung unangetastet lässt. Rein
        // additiv/opportunistisch: bleibt danach dennoch ein Grad->2-Knoten übrig, greift unten
        // exakt der bisherige Fehlerpfad.
        TrySeparatePinchLoops(boundary);
        // TrySeparatePinchLoops kann Points.Add(...) auslösen (Pinch-Vertex-Duplizierung); die davor
        // erfasste pointSpan kann dadurch auf ein reallozierte, veraltetes Backing-Array zeigen —
        // vor jeder weiteren Verwendung neu erfassen.
        pointSpan = CollectionsMarshal.AsSpan(Points);

        // Schließe Ringe
        bool t6cRingFinderOk = RingFinder.TryExtractSafeRings(boundary, out var rings);
#if DEBUG
        T6cDiagnostics.Record(t6cCloneFullyResolved, t6cRingFinderOk && boundary.Count == 0);
#endif
        if (!t6cRingFinderOk)
        {
#if DEBUG
            Diagnostics.RingFinderFail++;
#endif
            return false;
        }

        // Versuche Ringe den Surfaces zuzuordnen
        for (int i = 0; i < rings.Count; i++)
        {
            List<(int Vertex, int SurfaceIndex)>? ring = rings[i];
            var surfacesInRing = new BitSet(ring.Count);
            foreach (var (_, surfaceIndex) in ring)
            {
                surfacesInRing.Add(surfaceIndex);
            }

            // Process each extracted ring
            int minSurfaceIndex = -1;
            double minSumSq = double.MaxValue;

            foreach (int surfaceIndex in surfacesInRing)
            {
                double sum = 0;
                var plane = SurfacePlanes[surfaceIndex];
                foreach (var (pi, _) in ring)
                {
                    var dist = plane.DistanceToPoint(pointSpan[pi]);
                    double distSq = dist * dist;
                    if (distSq > Precision.PlaneThresholdSquared)
                    {
                        sum = double.MaxValue;
                        break;
                    }
                    sum += distSq;
                }
                if (sum < minSumSq)
                {
                    minSumSq = sum;
                    minSurfaceIndex = surfaceIndex;
                }
            }
            if (minSurfaceIndex < 0)
                continue;

            var contourEdges = SurfaceContours[minSurfaceIndex].Edges;
            var contourPoints = SurfaceContours[minSurfaceIndex].PointIndices;

            // Design Break „Triangulations-Endspiel" T3: Ring-Vertices, die die Zielkontur an einem
            // gemeinsamen Punkt OHNE gemeinsame Kante berühren (Vertex-Pinch — ein Grad-4-Hub-Vertex,
            // OGC-konform gültig), werden BEWUSST NICHT dupliziert. Ein früherer Versuch, den Vertex
            // analog TrySeparatePinchLoopsPass/D3 vorab zu duplizieren, wurde per DDn-Experiment
            // verworfen: die Duplizierung erzeugt zwei Punkte mit exakt identischen Koordinaten, die
            // die SPÄTERE Export-Triangulierung (SurfaceCheck.GetTriangles, eigene, toleranzbasierte
            // Re-Deduplizierung) zuverlässig wieder zusammenführt (Distanz 0 ≤ jede Toleranz) — der
            // Grad-4-Hub entsteht dort unverändert erneut, nur eine Pipeline-Stufe später. Die
            // Winding-Number-Klassifizierung (ClassifyFaces/TryGetBoundaryContour) kommt mit dem
            // gemeinsamen Vertex direkt klar (DDn: 11 verbessert/0 regressiert OHNE Duplizierung,
            // gegenüber 11 verbessert/1 regressiert MIT Duplizierung — die Duplizierung war die
            // Ursache der einzigen Regression, nicht die Lösung für ein bestehendes Problem).
            var correctedRing = ring;

            bool usedTriangulation = false;
            if (Topology2D.SurfaceCheck.TryBuildTriangulationFromContourAndRing(Precision, SurfacePlanes[minSurfaceIndex],
                    pointSpan, contourPoints, contourEdges, correctedRing,
                    out var triangulation, out var ringMin, out var ringScaleToDouble, out var vertexToGlobal,
                    out _, out _)
                && triangulation is not null
                && triangulation.TryGetBoundaryContour(Precision, ringMin, ringScaleToDouble, requireUniformWinding: false,
                    out _, out var boundaryEdges, out _))
            {
                var newContourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
                var newContourPoints = new BitSet();
                bool allMapped = true;
                foreach (var edge in boundaryEdges)
                {
                    int s = vertexToGlobal[edge.Source];
                    int t = vertexToGlobal[edge.Target];
                    if (s < 0 || t < 0) { allMapped = false; break; }
                    newContourEdges.Add(new OrientedEdge(s, t));
                    newContourPoints.Add(s);
                    newContourPoints.Add(t);
                }
                if (allMapped)
                {
                    SurfaceContours[minSurfaceIndex].ReplaceTopology(newContourPoints, newContourEdges);
                    // Design Break „Solid-weite Dreiecksstruktur" Stufe 5: GlobalMesh/SurfaceTopologies/
                    // SurfaceLocalCoords2D nach jeder Kontur-Mutation synchron halten.
                    RefreshSurfaceGlobalStructures(minSurfaceIndex, pointSpan);
                    usedTriangulation = true;
#if DEBUG
                    Diagnostics.RingAssignmentViaTriangulation++;
#endif
                }
            }

            if (!usedTriangulation)
            {
#if DEBUG
                Diagnostics.RingAssignmentViaFallback++;
#endif
                int src = correctedRing[^1].Vertex;
                var newPoints = new BitSet();
                foreach (var (tgt, surfaceIndex) in correctedRing)
                {
                    var edge = new OrientedEdge() { Source = src, Target = tgt };
                    if (contourEdges.Remove(edge))
                    {
                        contourPoints.Remove(tgt);
                        contourPoints.Remove(src);
                    }
                    else
                    {
                        contourEdges.Add(edge.Flipped);
                        newPoints.Add(src);
                        newPoints.Add(tgt);
                    }
                    src = tgt;
                }
                contourPoints.UnionWith(newPoints);
            }

            rings.RemoveAt(i);
            i--;
        }

        // Offene Ringe werden neues Surface
        foreach (var ring in rings)
        {

            int src = ring[^1].Vertex;
            var contourPoints = new BitSet();
            var contourEdges = new HashSet<OrientedEdge>(ring.Count);
            // orderedPoints in Ring-Umlaufreihenfolge — CalculatePolygonArea benötigt
            // die Polygonreihenfolge, nicht die (sortierte) BitSet-Reihenfolge
            var orderedPoints = new List<Vector256<double>>(ring.Count);
            foreach (var (tgt, surfaceIndex) in ring)
            {
                var edge = new OrientedEdge() { Source = tgt, Target = src };
                contourEdges.Add(edge);
                src = tgt;
                if (contourPoints.Add(src))
                    orderedPoints.Add(pointSpan[src]);
            }

            if (!IPlane.TryCreate(PlaneKind.General, Precision, pointSpan, contourPoints, out var plane) || plane is null)
            {
#if DEBUG
                Diagnostics.PlaneFail++;
#endif
                return false;
            }

            // Design Break „Triangulations-Endspiel" T4: statt die Kontur direkt aus den rohen
            // Ring-Kanten zu übernehmen (keinerlei geometrische Validierung), denselben Baustein
            // nutzen, den SurfaceBuilder.TryRepairSurface für jede normale Surface-Reparatur nutzt
            // (Dedup + constrained Delaunay + Winding-Number-Klassifizierung + Snap-Rounding bei
            // echten Selbstüberschneidungen) — liefert außerdem ein TriangulationTopology-Snapshot,
            // das für neue Surfaces bisher immer null blieb. Ring-Punktreihenfolge/-richtung bleibt
            // IDENTISCH zur bisherigen rohen Konstruktion (edge = (tgt, src)), um die
            // Orientierungs-Konvention nicht zu verändern.
            var newSurfaceId = NewSurfaceId();
            SurfaceContour? contour = null;
            Topology2D.Indexed.TriangulationTopology? topology = null;

            var localPoints2d = new List<Vector128<double>>(ring.Count);
            var globalToLocal = new Dictionary<int, int>(ring.Count);
            var localEdges = new List<OrientedEdge>(ring.Count);
            var localMin = Vector128.Create(double.MaxValue);
            var localMax = Vector128.Create(double.MinValue);

            // Lokale Funktion nimmt pointSpan (ReadOnlySpan, ref-ähnlicher Typ) explizit als Parameter
            // entgegen -- ref-ähnliche Typen aus dem umschließenden Scope dürfen lokale Funktionen
            // sonst nicht implizit "einfangen" (CS9108, gleiche Lektion wie in SurfaceCheck.cs).
            int LocalIndexOf(int globalIndex, ReadOnlySpan<Vector256<double>> points3d)
            {
                if (globalToLocal.TryGetValue(globalIndex, out int li))
                    return li;
                li = localPoints2d.Count;
                var p2d = plane.ProjectToLocal(points3d[globalIndex]);
                localPoints2d.Add(p2d);
                globalToLocal[globalIndex] = li;
                localMin = Vector128.Min(localMin, p2d);
                localMax = Vector128.Max(localMax, p2d);
                return li;
            }

            int localSrc = ring[^1].Vertex;
            foreach (var (localTgt, _) in ring)
            {
                localEdges.Add(new OrientedEdge(LocalIndexOf(localTgt, pointSpan), LocalIndexOf(localSrc, pointSpan)));
                localSrc = localTgt;
            }

            if (Topology2D.SurfaceCheck.TryCreatePolygonPatch(newSurfaceId, Precision, plane, pointSpan,
                    localMin, localMax, CollectionsMarshal.AsSpan(localPoints2d), CollectionsMarshal.AsSpan(localEdges),
                    out var newPoints3d, out var patchedContour, out topology, out _)
                && patchedContour is not null)
            {
                if (newPoints3d.Length > 0)
                {
                    Points.AddRange(newPoints3d);
                    // PointSurfaces muss parallel zu Points bleiben (RecalculatePoints indiziert
                    // beide 1:1) -- an dieser Stelle in FindHolesAndOrientSurfaces ist PointSurfaces
                    // bereits befüllt (siehe TrySeparatePinchLoopsPass/D3, gleiches Muster:
                    // Points.Add + PointSurfaces.Add(new BitSet()) IMMER zusammen).
                    for (int newIdx = 0; newIdx < newPoints3d.Length; newIdx++)
                        PointSurfaces.Add(new BitSet());
                    pointSpan = CollectionsMarshal.AsSpan(Points);
                }
                contour = patchedContour;
#if DEBUG
                Diagnostics.NewSurfaceViaTriangulation++;
#endif
            }
            else
            {
                var area = VectorExtensions.CalculatePolygonArea(CollectionsMarshal.AsSpan(orderedPoints), plane.Normal);
                contour = new SurfaceContour(contourPoints, contourEdges, area);
                topology = null;
#if DEBUG
                Diagnostics.NewSurfaceViaFallback++;
#endif
            }

            SurfaceGmlIds.Add(newSurfaceId);
            SurfaceTypes.Add(SurfaceType.Roof);
            SurfaceAttributes.Add([]);
            SurfaceErrors.Add(SurfaceError.None);
            SurfaceCorrections.Add(SurfaceCorrection.NewSurface);
            SurfaceTriangleIndices.Add([]); // Wird später gefüllt, wenn die Dreiecksvermaschung stattfindet
            SurfacePlanes.Add(plane!);
            SurfaceContours.Add(contour);
            SurfaceTopologies.Add(topology);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 2: dauerhafte feste 2D-Koordinaten
            // auch fuer neu angelegte Roof-Surfaces befuellen (Listen muessen parallel bleiben).
            SurfaceLocalCoords2D.Add(BuildFixedLocalCoords2D(contour.PointIndices, plane!, pointSpan));
            DebugEarlyNormal.Add(plane!.Normal);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 3: Dreiecke in den gemeinsamen,
            // global indizierten Speicher uebernehmen, siehe GlobalTriangleMesh-Doku.
            SurfaceGlobalMeshStartTriangle.Add(topology is null ? -1 : GlobalMesh.AppendTopology(topology));
        }

#if DEBUG
        if (boundary.Count != 0)
        {
            Diagnostics.LeftoverEdgesAtEnd++;
            ClassifyNonManifoldVertices(boundary);
        }
        else
            Diagnostics.SuccessViaRings++;

        CrossCheckTriangulationEndgame(participants, pointSpan);
        CrossCheckComponentBasedNewSurfaces(participants, pointSpan, boundarySnapshot, t6NewSurfaceIndexBaseline);
        CrossCheckFixedGridScale(participants, pointSpan);
        CrossCheckFixedLocalCoordsPersistence(participants, pointSpan);
        CrossCheckGlobalTriangleMesh(participants);
        CrossCheckGhostStitching(participants, mesh!);
        CrossCheckIndependentAdjacency(participants, mesh!);
#endif
        return boundary.Count == 0;
    }

    /// <summary>
    /// Design Break „Triangulations-Endspiel" T5d: produktive Migration des Ring-Zuordnungsfalls (T3s
    /// bisheriger alleiniger Zuständigkeitsbereich) auf den in T5b additiv verifizierten,
    /// komponenten-basierten Mechanismus. Löst NUR den Fall „offene Randkomponente gehört zu einer
    /// bestehenden Fläche" — der „Komponente wird neue Fläche"-Fall (T4) bleibt unverändert und läuft
    /// weiterhin über D3+RingFinder auf dem, was hier übrig bleibt. Kette:
    /// <see cref="AssignBoundaryComponentsToNearestSurface"/> (reine Konnektivität + PlaneThreshold-
    /// Distanz, kein Ebenen-Fit nötig — T5cs Cross-Check zeigte, dass ein unabhängiger Ebenen-Fit für
    /// diese Fälle der fragile Schritt wäre) → <see cref="Topology2D.SurfaceCheck.TryBuildTriangulationFromContourAndEdges"/>
    /// (T5a-a) je betroffener Fläche. Läuft VOR D3/RingFinder auf dem ROHEN Zustand von
    /// <paramref name="boundary"/>; bei Erfolg werden die betroffenen Kanten aus
    /// <paramref name="boundary"/> entfernt (für D3/RingFinder/T3 nicht mehr sichtbar), bei JEDEM
    /// Fehlschlag bleiben sie unangetastet und durchlaufen anschließend unverändert den bisherigen
    /// D3+RingFinder+T3-Pfad (Sicherheitsnetz-Prinzip wie bei jeder vorherigen Migration in diesem
    /// Projekt: nie schlechter als der Status quo, nur zusätzliche Fälle gewinnen).
    /// </summary>
    private void TryResolveBoundaryComponentsAgainstExistingSurfaces(List<OrientedEdge> boundarySnapshot,
        BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan, BoundaryGraph boundary)
    {
        var assignment = AssignBoundaryComponentsToNearestSurface(boundarySnapshot, participants, pointSpan,
            out _, out _);

        foreach (var (surfaceIndex, edges) in assignment)
        {
            var contourEdges = SurfaceContours[surfaceIndex].Edges;
            var contourPoints = SurfaceContours[surfaceIndex].PointIndices;
            var candidateEdges = new HashSet<OrientedEdge>(edges);

            if (!Topology2D.SurfaceCheck.TryBuildTriangulationFromContourAndEdges(Precision, SurfacePlanes[surfaceIndex],
                    pointSpan, contourPoints, contourEdges, candidateEdges,
                    out var triangulation, out var min, out var scaleToDouble, out var vertexToGlobal,
                    out _, out _)
                || triangulation is null
                || !triangulation.TryGetBoundaryContour(Precision, min, scaleToDouble, requireUniformWinding: false,
                    out _, out var boundaryEdges, out _))
            {
#if DEBUG
                Diagnostics.ComponentAssignmentFallback++;
#endif
                continue;
            }

            var newContourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
            var newContourPoints = new BitSet();
            bool allMapped = true;
            foreach (var edge in boundaryEdges)
            {
                int s = vertexToGlobal[edge.Source];
                int t = vertexToGlobal[edge.Target];
                if (s < 0 || t < 0) { allMapped = false; break; }
                newContourEdges.Add(new OrientedEdge(s, t));
                newContourPoints.Add(s);
                newContourPoints.Add(t);
            }
            if (!allMapped)
            {
#if DEBUG
                Diagnostics.ComponentAssignmentFallback++;
#endif
                continue;
            }

            SurfaceContours[surfaceIndex].ReplaceTopology(newContourPoints, newContourEdges);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 5: siehe Kommentar an der T3-Stelle oben.
            RefreshSurfaceGlobalStructures(surfaceIndex, pointSpan);
            foreach (var edge in edges)
                boundary.Remove(edge, out _);
#if DEBUG
            Diagnostics.ComponentAssignmentResolved++;
#endif
        }
    }

#if DEBUG
    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Triangulations-Endspiel", Schritt T1): rekonstruiert je
    /// teilnehmender Surface mit vorhandenem <see cref="SurfaceTopologies"/>-Eintrag eine
    /// <see cref="Topology2D.Indexed.Triangulation"/> per <see cref="Topology2D.Indexed.Triangulation.TryRehost"/>
    /// aus dem gespeicherten Topologie-Schnappschuss und den AKTUELLEN globalen 3D-Punkten, liest
    /// deren Randkontur erneut aus (<see cref="Topology2D.Indexed.Triangulation.TryGetBoundaryContour"/>)
    /// und vergleicht sie mit der tatsächlichen, produktiv gepflegten <see cref="SurfaceContours"/>[s]
    /// (die zwischen Reparatur und hier ggf. durch Sync/D2/D4/D6/D7 mutiert wurde — der Vergleich
    /// prüft also nicht nur den Rehost-Mechanismus selbst, sondern auch, dass er mit einer seither
    /// veränderten Kontur noch übereinstimmt). Reiner Rundtrip auf der EIGENEN Ebene der Surface,
    /// noch OHNE Einfügen fremder Randkanten (das ist Schritt T2) — validiert die Grundlage, bevor
    /// darauf aufgebaut wird. Rein additiv/lesend, kein Einfluss auf die produktive Heilung.
    /// </summary>
    public static class TriangulationEndgameDiagnostics
    {
        public static int Compared;
        public static int Identical;
        public static int Mismatch;
        public static int RehostFail;
        public static int ContourFail;
        public static int NoTopology;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation-Endspiel Cross-Check (Design Break T1) ===");
            Console.WriteLine($"  Kein Topology-Schnappschuss vorhanden: {NoTopology}");
            Console.WriteLine($"  TryRehost fehlgeschlagen: {RehostFail}");
            Console.WriteLine($"  TryGetBoundaryContour fehlgeschlagen: {ContourFail}");
            Console.WriteLine($"  verglichen={Compared}, identisch={Identical}, abweichend={Mismatch}");
        }
    }
#endif

    /// <summary>
    /// Design Break „Triangulations-Endspiel" T5b: ordnet jede ZUSAMMENHÄNGENDE KOMPONENTE der rohen
    /// offenen Randkantenmenge (per Union-Find über Kanten-Endpunkte gebildet — ein physisches Loch
    /// kann aus mehreren, sich an Pinch-Vertices berührenden Segmenten bestehen) ALS GANZES der
    /// geometrisch nächstgelegenen Kandidaten-Fläche zu, statt wie in T5a jede Kante einzeln.
    /// T5a hat gemessen, dass reine Pro-Kante-Zuordnung strukturell untauglich ist (81 %
    /// Build-Fehlschlag, da einzelne Kanten desselben Lochs bei verschiedenen Flächen landen und die
    /// resultierende Kantenmenge dann keinen geschlossenen Rand mehr bildet) — die Komponente ist die
    /// richtige Granularität, um die Geschlossenheit zu erhalten. `PlaneThreshold`-Gate wird auf JEDEN
    /// Vertex der Komponente angewandt (überschreitet ein einziger Punkt die Schwelle, disqualifiziert
    /// die Fläche), unter allen qualifizierenden Kandidaten die mit minimaler Summe der quadrierten
    /// Abstände gewählt — exakt T3s ring-weites <c>minSumSq</c>-Kriterium, nur auf eine per
    /// Konnektivität (statt per <see cref="RingFinder"/>) gebildete Komponente angewandt. Ganze
    /// Komponente gegen alle Kandidaten bewertet, daher von der Bearbeitungsreihenfolge unabhängig
    /// (Order-Dependency-Leitplanke). Komponenten ohne qualifizierende Fläche bleiben unassigned
    /// (<paramref name="componentEdgeGroups"/>/<paramref name="assignedSurfacePerComponent"/> geben
    /// jede Komponente mit ihrer Zuordnung -1 zurück — Vorstufe für den T4-Neue-Surface-Rest-Zweck).
    /// Bewusst NICHT DEBUG-only: in T5b nur aus dem Cross-Check heraus aufgerufen, ist aber bereits
    /// die für eine spätere produktive Migration (T5c) vorgesehene Form.
    /// </summary>
    private Dictionary<int, List<OrientedEdge>> AssignBoundaryComponentsToNearestSurface(
        List<OrientedEdge> edges, BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan,
        out List<List<OrientedEdge>> componentEdgeGroups, out int[] assignedSurfacePerComponent)
    {
        var result = new Dictionary<int, List<OrientedEdge>>();
        componentEdgeGroups = [];
        if (edges.Count == 0)
        {
            assignedSurfacePerComponent = [];
            return result;
        }

        var parent = new Dictionary<int, int>();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) parent[ra] = rb;
        }
        foreach (var edge in edges)
        {
            parent.TryAdd(edge.Source, edge.Source);
            parent.TryAdd(edge.Target, edge.Target);
            Union(edge.Source, edge.Target);
        }

        var componentsByRoot = new Dictionary<int, List<OrientedEdge>>();
        foreach (var edge in edges)
        {
            int root = Find(edge.Source);
            if (!componentsByRoot.TryGetValue(root, out var list))
            {
                list = new List<OrientedEdge>();
                componentsByRoot[root] = list;
            }
            list.Add(edge);
        }

        var assignedList = new List<int>(componentsByRoot.Count);
        foreach (var componentEdges in componentsByRoot.Values)
        {
            var componentVertices = new BitSet();
            foreach (var edge in componentEdges)
            {
                componentVertices.Add(edge.Source);
                componentVertices.Add(edge.Target);
            }

            int bestSurface = -1;
            double bestSumSq = double.MaxValue;
            foreach (int surfaceIndex in participants)
            {
                var plane = SurfacePlanes[surfaceIndex];
                double sum = 0;
                bool qualifies = true;
                foreach (int v in componentVertices)
                {
                    double d = plane.DistanceToPoint(pointSpan[v]);
                    double sq = d * d;
                    if (sq > Precision.PlaneThresholdSquared)
                    {
                        qualifies = false;
                        break;
                    }
                    sum += sq;
                }
                if (!qualifies)
                    continue;
                if (sum < bestSumSq)
                {
                    bestSumSq = sum;
                    bestSurface = surfaceIndex;
                }
            }

            componentEdgeGroups.Add(componentEdges);
            assignedList.Add(bestSurface);

            if (bestSurface < 0)
                continue;

            if (!result.TryGetValue(bestSurface, out var assignedEdges))
            {
                assignedEdges = new List<OrientedEdge>();
                result[bestSurface] = assignedEdges;
            }
            assignedEdges.AddRange(componentEdges);
        }

        assignedSurfacePerComponent = [.. assignedList];
        return result;
    }

    /// <summary>
    /// Design Break „Triangulations-Endspiel" T6a: baut aus einer Komponenten-Kantenliste (roh, aus
    /// <see cref="AssignBoundaryComponentsToNearestSurface"/>s <c>componentEdgeGroups</c>) genau wie
    /// der bestehende, produktive T4-Block „Offene Ringe werden neues Surface" eine eigenständige neue
    /// Surface: eigener Ebenen-Fit (<see cref="IPlane.TryCreate"/>) + Triangulation-Patch
    /// (<see cref="Topology2D.SurfaceCheck.TryCreatePolygonPatch"/>). Randkanten-Richtungskonvention
    /// (<c>edge.Flipped</c>) identisch zu T4 — dort wird pro Ring-Walk-Schritt <c>(tgt, src)</c> aus
    /// den ORIGINAL-Randkanten <c>(src, tgt)</c> gebildet, hier äquivalent pro Kante direkt geflippt,
    /// da eine Komponente (anders als ein <see cref="RingFinder"/>-Ring) keine zyklische Walk-Reihenfolge
    /// hat/braucht — die resultierende Kanten-/Punktmenge ist dieselbe (identisch zum bereits per DDn
    /// verifizierten T5c-Baustein, hier für T6a wiederhergestellt). Bei Erfolg werden neue Punkte
    /// (Snap-Rounding) exakt wie in T4 an <see cref="Points"/>/<see cref="PointSurfaces"/> angehängt
    /// (leere <see cref="BitSet"/> je neuem Punkt — von <see cref="Surface.RecalculatePoints"/> wegen
    /// <c>incidentSurfaces.Count == 0</c> übersprungen, daher auch nach Abschluss der produktiven
    /// Heilung als reiner DEBUG-Cross-Check gefahrlos aufrufbar).
    /// </summary>
    private bool TryBuildComponentSurface(List<OrientedEdge> componentEdges, ref ReadOnlySpan<Vector256<double>> pointSpan,
        out IPlane? plane, out SurfaceContour? contour)
    {
        plane = null;
        contour = null;

        var contourPoints = new BitSet();
        foreach (var edge in componentEdges)
        {
            contourPoints.Add(edge.Source);
            contourPoints.Add(edge.Target);
        }

        if (!IPlane.TryCreate(PlaneKind.General, Precision, pointSpan, contourPoints, out var fittedPlane) || fittedPlane is null)
        {
#if DEBUG
            T6EndgameDiagnostics.PlaneFitFail++;
#endif
            return false;
        }

        var localPoints2d = new List<Vector128<double>>(componentEdges.Count);
        var globalToLocal = new Dictionary<int, int>(componentEdges.Count);
        var localEdges = new List<OrientedEdge>(componentEdges.Count);
        var localMin = Vector128.Create(double.MaxValue);
        var localMax = Vector128.Create(double.MinValue);

        // Lokale Funktion nimmt pointSpan explizit als Parameter entgegen -- ref-ähnliche Typen dürfen
        // sonst nicht implizit eingefangen werden (CS9108, gleiche Lektion wie im T4-Block).
        int LocalIndexOf(int globalIndex, ReadOnlySpan<Vector256<double>> points3d)
        {
            if (globalToLocal.TryGetValue(globalIndex, out int li))
                return li;
            li = localPoints2d.Count;
            var p2d = fittedPlane.ProjectToLocal(points3d[globalIndex]);
            localPoints2d.Add(p2d);
            globalToLocal[globalIndex] = li;
            localMin = Vector128.Min(localMin, p2d);
            localMax = Vector128.Max(localMax, p2d);
            return li;
        }

        foreach (var edge in componentEdges)
        {
            localEdges.Add(new OrientedEdge(LocalIndexOf(edge.Target, pointSpan), LocalIndexOf(edge.Source, pointSpan)));
        }

        if (!Topology2D.SurfaceCheck.TryCreatePolygonPatch("T6CrossCheck", Precision, fittedPlane, pointSpan,
                localMin, localMax, CollectionsMarshal.AsSpan(localPoints2d), CollectionsMarshal.AsSpan(localEdges),
                out var newPoints3d, out var patchedContour, out _, out _)
            || patchedContour is null)
        {
#if DEBUG
            T6EndgameDiagnostics.PatchFail++;
#endif
            return false;
        }

        if (newPoints3d.Length > 0)
        {
            Points.AddRange(newPoints3d);
            for (int newIdx = 0; newIdx < newPoints3d.Length; newIdx++)
                PointSurfaces.Add(new BitSet());
            pointSpan = CollectionsMarshal.AsSpan(Points);
        }

        plane = fittedPlane;
        contour = patchedContour;
        return true;
    }

#if DEBUG
    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Triangulations-Endspiel", Schritt T6a): misst, ob der
    /// Komponenten-basierte Neue-Surface-Ansatz (<see cref="TryBuildComponentSurface"/>, identischer
    /// Ebenen-Fit+Patch-Mechanismus wie T4, nur auf per Union-Find gebildeten Komponenten statt
    /// <see cref="RingFinder"/>-Ringen) den heute produktiven D3+RingFinder+T4-Pfad ersetzen könnte —
    /// OHNE die vorherige Zuordnungsentscheidung zu bestehenden Flächen (T5d) zu wiederholen: nur
    /// Komponenten, für die <see cref="AssignBoundaryComponentsToNearestSurface"/> überhaupt KEINEN
    /// Kandidaten fand (<c>bestSurface == -1</c> — strukturell garantiert dieselbe Menge, die auch
    /// nach T5d noch in <c>boundary</c> verbleibt), werden betrachtet. Vergleicht zusätzlich
    /// aggregiert (pro Aufruf von <see cref="FindHolesAndOrientSurfaces"/>) die Anzahl so gebauter
    /// Surfaces gegen die tatsächlich vom produktiven T4-Block neu angelegten (Surfaces mit Index
    /// &gt;= der vor D3/RingFinder erfassten Baseline — <see cref="TryBuildComponentSurface"/>s eigene
    /// <see cref="Points"/>/<see cref="PointSurfaces"/>-Mutationen sind dabei inert, siehe dessen
    /// Doc-Kommentar). Misst außerdem separat, wie viele Komponenten INTERN einen Pinch-Vertex (Grad
    /// &gt; 2 innerhalb der Komponente selbst) enthalten und ob der Patch sie OHNE jede D3-artige
    /// Vorab-Trennung korrekt trägt (direkter Test der T3-Lektion: Winding-Number klassifiziert
    /// Grad-4-Hubs bereits selbstständig). Rein additiv/lesend bzgl. der produktiven Heilung.
    /// </summary>
    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Triangulations-Endspiel", Schritt T6c): vergleicht, ob
    /// <see cref="RingFinder.TryExtractSafeRings"/> die nach T5d verbleibende offene Randkantenmenge
    /// bereits OHNE D3-Vorbehandlung (<see cref="TrySeparatePinchLoops"/>) vollständig auflösen kann
    /// (Klon-Lauf VOR D3, siehe Aufrufstelle) gegen das tatsächliche produktive Ergebnis MIT D3. Ein
    /// Aufruf, bei dem der Klon (ohne D3) NICHT vollständig auflöst, aber die Produktion (mit D3) DOCH,
    /// ist der direkte Beleg, dass D3 noch echte Arbeit leistet. Rein additiv/lesend.
    /// </summary>
    public static class T6cDiagnostics
    {
        public static int Compared;
        public static int D3Unnecessary;
        public static int D3Necessary;
        public static int NeitherResolved;
        public static int CloneResolvedButProductionDidNot;

        public static void Record(bool cloneFullyResolved, bool productionFullyResolved)
        {
            Compared++;
            if (cloneFullyResolved && productionFullyResolved) D3Unnecessary++;
            else if (!cloneFullyResolved && productionFullyResolved) D3Necessary++;
            else if (!cloneFullyResolved && !productionFullyResolved) NeitherResolved++;
            else CloneResolvedButProductionDidNot++;
        }

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation-Endspiel Cross-Check (Design Break T6c, D3-Notwendigkeit fuer RingFinder) ===");
            Console.WriteLine($"  Verglichen={Compared}");
            Console.WriteLine($"  D3 unnoetig (RingFinder loest auch ohne D3 vollstaendig auf)={D3Unnecessary}");
            Console.WriteLine($"  D3 noetig (nur MIT D3 vollstaendig aufgeloest)={D3Necessary}");
            Console.WriteLine($"  Weder mit noch ohne D3 vollstaendig aufgeloest={NeitherResolved}");
            Console.WriteLine($"  Unerwartet: ohne D3 aufgeloest, MIT D3 nicht (sollte nie auftreten)={CloneResolvedButProductionDidNot}");
        }
    }

    public static class T6EndgameDiagnostics
    {
        public static int ComponentsConsidered;
        public static int PlaneFitFail;
        public static int PatchFail;
        public static int BuildSucceeded;
        public static int ComponentsWithInternalPinch;
        public static int InternalPinchBuildSucceeded;
        public static int CallsCompared;
        public static int CallsCountMatch;
        public static int CallsCountMismatch;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation-Endspiel Cross-Check (Design Break T6a, Komponente->neue Flaeche ohne D3/RingFinder) ===");
            Console.WriteLine($"  Betrachtete Komponenten (kein Kandidat fuer bestehende Flaeche)={ComponentsConsidered}");
            Console.WriteLine($"  Ebenen-Fit fehlgeschlagen={PlaneFitFail}, Patch fehlgeschlagen={PatchFail}, erfolgreich gebaut={BuildSucceeded}");
            Console.WriteLine($"  Komponenten mit internem Pinch-Vertex={ComponentsWithInternalPinch}, davon ohne D3 erfolgreich gebaut={InternalPinchBuildSucceeded}");
            Console.WriteLine($"  Aufrufe verglichen={CallsCompared}, Anzahl neuer Flaechen stimmt ueberein={CallsCountMatch}, weicht ab={CallsCountMismatch}");
        }
    }

    /// <summary>Siehe <see cref="T6EndgameDiagnostics"/> für den Zweck. Läuft am Ende von <see cref="FindHolesAndOrientSurfaces"/>, wenn <see cref="SurfaceContours"/> bereits final mutiert ist.</summary>
    private void CrossCheckComponentBasedNewSurfaces(BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan,
        List<OrientedEdge> boundarySnapshot, int newSurfaceIndexBaseline)
    {
        if (boundarySnapshot.Count == 0) return;

        AssignBoundaryComponentsToNearestSurface(boundarySnapshot, participants, pointSpan,
            out var componentEdgeGroups, out var assignedSurfacePerComponent);

        int builtThisCall = 0;
        for (int i = 0; i < componentEdgeGroups.Count; i++)
        {
            if (assignedSurfacePerComponent[i] >= 0)
                continue; // hat einen Kandidaten -- gehoert strukturell zu T5d, nicht zum Neue-Surface-Fall.

            var componentEdges = componentEdgeGroups[i];
            T6EndgameDiagnostics.ComponentsConsidered++;

            var degree = new Dictionary<int, int>();
            foreach (var edge in componentEdges)
            {
                degree.TryGetValue(edge.Source, out int ds);
                degree[edge.Source] = ds + 1;
                degree.TryGetValue(edge.Target, out int dt);
                degree[edge.Target] = dt + 1;
            }
            bool hasInternalPinch = false;
            foreach (var d in degree.Values)
            {
                if (d > 2) { hasInternalPinch = true; break; }
            }
            if (hasInternalPinch)
                T6EndgameDiagnostics.ComponentsWithInternalPinch++;

            if (!TryBuildComponentSurface(componentEdges, ref pointSpan, out _, out _))
                continue;

            T6EndgameDiagnostics.BuildSucceeded++;
            builtThisCall++;
            if (hasInternalPinch)
                T6EndgameDiagnostics.InternalPinchBuildSucceeded++;
        }

        int producedByProduction = SurfaceContours.Count - newSurfaceIndexBaseline;
        T6EndgameDiagnostics.CallsCompared++;
        if (builtThisCall == producedByProduction)
            T6EndgameDiagnostics.CallsCountMatch++;
        else
            T6EndgameDiagnostics.CallsCountMismatch++;
    }
#endif

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 1b (Nutzer-Erweiterung): projiziert einen
    /// 3D-Punkt in ein lokales 2D-Koordinatensystem, dessen Ursprung UND Rotationsachsen beide
    /// solid-weit fixiert sind (<paramref name="origin"/> = <see cref="Centroid"/>,
    /// <paramref name="globalAxis"/> = <see cref="GlobalAxis"/>) statt der heutigen, pro Fläche bei
    /// jedem Ebenen-Refit potenziell rotierenden <c>GeneralPlane</c>-eigenen Achsen. `axisX` ist die
    /// Projektion von <paramref name="globalAxis"/> in die Ebene (senkrecht zu <paramref name="normal"/>,
    /// normiert); Entartungsfall (globale Achse fast parallel zur Flächen-Normale, z. B. eine
    /// Giebelwand bei First-orientierter globaler Achse) fängt eine feste Ausweichrichtung
    /// (Welt-Z) ab, die ihrerseits nur entartet, wenn die Fläche selbst horizontal ist -- dann sind
    /// `normal` und `globalAxis` beide (nahe) vertikal/horizontal-komplementär und der zweite
    /// Ausweich (Welt-Y) greift.
    /// </summary>
    private static Vector128<double> ProjectToLocalFixedAxis(
        Vector256<double> point3d, Vector256<double> origin, Vector256<double> normal, Vector256<double> globalAxis,
        bool flipAxisY)
    {
        Vector256<double> axisX = ProjectPerpendicular(globalAxis, normal);
        if (Vector256.Dot(axisX, axisX) < 1e-12)
        {
            axisX = ProjectPerpendicular(Vector256.Create(0.0, 0.0, 1.0, 0.0), normal);
            if (Vector256.Dot(axisX, axisX) < 1e-12)
                axisX = ProjectPerpendicular(Vector256.Create(0.0, 1.0, 0.0, 0.0), normal);
        }
        axisX /= Vector256.Create(Math.Sqrt(Vector256.Dot(axisX, axisX)));
        var axisY = normal.CrossProduct(axisX);
        if (flipAxisY) axisY = -axisY;

        var d = point3d - origin;
        double px = Vector256.Dot(d, axisX);
        double py = Vector256.Dot(d, axisY);
        return Vector128.Create(px, py);
    }

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 1b: kalibriert EINMALIG pro Fläche, ob
    /// <see cref="ProjectToLocalFixedAxis"/>s Formel-Konvention (<c>axisY = normal × axisX</c>,
    /// Standard-rechtshändig) dieselbe Händigkeit hat wie <paramref name="plane"/>s EIGENES,
    /// intern verriegeltes <c>ProjectToLocal</c> -- über zwei synthetische Testvektoren statt über
    /// direkten Zugriff auf die (privaten) Achsen der Ebene. Notwendig, weil die tatsächliche
    /// Händigkeit von <c>GeneralPlane</c>/<c>VerticalPlane</c>/<c>HorizontalPlane</c> nach mehreren
    /// Flip-/Merge-Operationen entlang der Pipeline (T5c/MergeSurfaces/T3/T4/D3 usw.) empirisch nicht
    /// zuverlässig aus der Formel allein vorhergesagt werden konnte (root-caused per Shoelace-
    /// Handrechnung: dieselben 3 Punkte ergaben CCW in einem, CW im anderen Koordinatensystem).
    /// </summary>
    private static bool CalibrateAxisYFlip(IPlane plane, Vector256<double> origin, Vector256<double> normal)
    {
        Vector256<double> v1 = Vector256.Create(0.0, 0.0, 1.0, 0.0);
        Vector256<double> v2 = Vector256.Create(0.0, 1.0, 0.0, 0.0);
        var cross3d = v1.CrossProduct(v2);
        if (Vector256.Dot(cross3d, cross3d) < 1e-9)
        {
            v2 = Vector256.Create(1.0, 0.0, 0.0, 0.0);
            cross3d = v1.CrossProduct(v2);
        }
        double tripleProduct = Vector256.Dot(cross3d, normal);

        var baseDyn = plane.ProjectToLocal(origin);
        var u1 = plane.ProjectToLocal(origin + v1) - baseDyn;
        var u2 = plane.ProjectToLocal(origin + v2) - baseDyn;
        double det2d = (u1.GetElement(0) * u2.GetElement(1)) - (u1.GetElement(1) * u2.GetElement(0));

        return Math.Sign(det2d) != Math.Sign(tripleProduct);
    }

    /// <summary>Projiziert <paramref name="v"/> senkrecht auf die Ebene mit Normale <paramref name="normal"/> (KEINE Normierung).</summary>
    private static Vector256<double> ProjectPerpendicular(Vector256<double> v, Vector256<double> normal)
    {
        double dot = Vector256.Dot(v, normal);
        return v - (normal * Vector256.Create(dot));
    }

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 2: baut die dauerhaft gespeicherten festen
    /// 2D-Rasterkoordinaten für ALLE aktuellen <paramref name="pointIndices"/> einer Fläche
    /// (<see cref="SurfaceLocalCoords2D"/>-Doku für den Zweck). Liefert <c>null</c>, wenn die feste
    /// Skala für diese Fläche überläuft (<see cref="Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale"/>) --
    /// die Fläche bleibt dann von Stufe 2 unberührt, bestehendes Verhalten unverändert (Aufrufer
    /// speichert <c>null</c> statt einer unvollständigen Tabelle, kein Korrektheitsrisiko).
    /// </summary>
    internal Dictionary<int, Vector128<long>>? BuildFixedLocalCoords2D(
        BitSet pointIndices, IPlane plane, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        if (pointIndices.Count == 0) return null;

        bool flipAxisY = CalibrateAxisYFlip(plane, Centroid, plane.Normal);

        var local2d = new Vector128<double>[pointIndices.Count];
        var globalIdx = new int[pointIndices.Count];
        int i = 0;
        foreach (int gi in pointIndices)
        {
            globalIdx[i] = gi;
            local2d[i] = ProjectToLocalFixedAxis(pointSpan[gi], Centroid, plane.Normal, GlobalAxis, flipAxisY);
            i++;
        }

        if (!Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale(local2d, Vector128<double>.Zero,
                Precision.Decimals, out var scaleToInteger, out _, out _, Precision.PointThreshold))
            return null;

        var result = new Dictionary<int, Vector128<long>>(pointIndices.Count);
        for (int j = 0; j < globalIdx.Length; j++)
            result[globalIdx[j]] = local2d[j].ToIntegerGrid(Vector128<double>.Zero, scaleToInteger);
        return result;
    }

    /// <summary>
    /// Baut aus bereits projizierten lokalen 2D-Punkten (<paramref name="local2d"/>, indiziert über
    /// <paramref name="globalToLocal"/>) und der TATSÄCHLICHEN Randkantenmenge einer Fläche
    /// (<paramref name="globalEdges"/>) über den produktiven Dedup+Sort+Constrain-Pfad (identisch zu
    /// <c>SurfaceCheck.TryFastPath</c>) eine frische Triangulation und liest deren Randkontur aus
    /// (zurückübersetzt in globale Punktindizes) -- wahlweise mit dynamischer
    /// (<see cref="Topology2D.Indexed.Triangulation.TryDetermineGridScale"/>) oder fester
    /// (<see cref="Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale"/>) Skala.
    /// </summary>
    private bool TryRebuildContourFromScratch(ReadOnlySpan<Vector128<double>> local2d,
        Dictionary<int, int> globalToLocal, HashSet<OrientedEdge> globalEdges, Vector128<double> origin,
        bool useFixed, out HashSet<OrientedEdge> edgesGlobal)
    {
        return TryRebuildContourFromScratch(local2d, globalToLocal, globalEdges, origin, useFixed,
            out edgesGlobal, out _, out _);
    }

    /// <summary>
    /// Wie die Kurzform oben, liefert zusätzlich die aufgebaute <see cref="Topology2D.Indexed.Triangulation"/>
    /// selbst und die Lokal→Global-Abbildung (für <see cref="Topology2D.Indexed.Triangulation.ExportTopology"/>,
    /// siehe Design Break „Solid-weite Dreiecksstruktur" Stufe 5: <c>RefreshSurfaceGlobalStructures</c>
    /// nutzt exakt denselben, bereits seit Stufe 1 verifizierten Dedup+Sort+Constrain-Pfad). Bewusst NICHT
    /// DEBUG-only (anders als die Kurzform-Aufrufer aus Stufe 1/1b): Stufe 5 ruft diese Methode PRODUKTIV auf.
    /// </summary>
    private bool TryRebuildContourFromScratch(ReadOnlySpan<Vector128<double>> local2d,
        Dictionary<int, int> globalToLocal, HashSet<OrientedEdge> globalEdges, Vector128<double> origin,
        bool useFixed, out HashSet<OrientedEdge> edgesGlobal,
        out Topology2D.Indexed.Triangulation? triangulation, out int[] vertexToGlobal)
    {
        edgesGlobal = [];
        triangulation = null;
        vertexToGlobal = [];

        Vector128<double> scaleToInteger;
        double deduplicationTolerance;
        if (useFixed)
        {
            Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale(local2d, origin, Precision.Decimals,
                out scaleToInteger, out _, out deduplicationTolerance, Precision.PointThreshold);
        }
        else
        {
            var max = Vector128.Create(double.MinValue);
            foreach (var p in local2d) max = Vector128.Max(max, p);
            if (!Topology2D.Indexed.Triangulation.TryDetermineGridScale(origin, max, Precision.PointThreshold,
                    out scaleToInteger, out _, out deduplicationTolerance))
                return false;
        }

        if (!Topology2D.Indexed.Triangulation.DeduplicateAndSortFirstFace(local2d, origin, scaleToInteger,
                deduplicationTolerance, out var uniqueGridPoints, out var mapping))
            return false;

        if (!Topology2D.Indexed.Triangulation.TryCreate(uniqueGridPoints, out var t) || t is null)
            return false;

        foreach (var edge in globalEdges)
        {
            if (!globalToLocal.TryGetValue(edge.Source, out int posSrc)
                || !globalToLocal.TryGetValue(edge.Target, out int posTgt))
                return false; // Kante referenziert einen Punkt ausserhalb PointIndices -- inkonsistent, abbrechen.
            if (!t.TryConstrainSegmentSnapped(mapping[posSrc], mapping[posTgt]))
                return false;
        }

        if (!t.TryGetBoundaryContour(Precision, Vector128<double>.Zero, Vector128<double>.Zero,
                requireUniformWinding: false, out _, out var boundaryEdges, out _))
            return false;

        // Lokal->global zurückuebersetzen: mapping[i] ist der finale Triangulation-Vertex fuer die
        // i-te Position in local2d -- den Rueckweg braucht ein Array, da mapping nur global->local geht.
        var localToGlobal = new int[uniqueGridPoints.Length];
        Array.Fill(localToGlobal, -1);
        foreach (var (gi, pos) in globalToLocal)
            localToGlobal[mapping[pos]] = gi;

        foreach (var edge in boundaryEdges)
        {
            int gs = localToGlobal[edge.Source];
            int gt = localToGlobal[edge.Target];
            if (gs < 0 || gt < 0) return false;
            edgesGlobal.Add(new OrientedEdge(gs, gt));
        }

        triangulation = t;
        vertexToGlobal = localToGlobal;
        return true;
    }

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 5: hält <see cref="SurfaceTopologies"/>/
    /// <see cref="SurfaceLocalCoords2D"/>/<see cref="GlobalMesh"/> nach einer Kontur-Mutation
    /// (<see cref="SurfaceContour.ReplaceTopology"/>) synchron -- Aufrufstelle nach JEDER
    /// ReplaceTopology-Stelle (D2/D4/D6/T3/T5d). Baut die Fläche komplett neu über den bereits
    /// verifizierten festen Dedup+Sort+Constrain-Pfad (identisch zu <see cref="BuildFixedLocalCoords2D"/>/
    /// <see cref="CrossCheckFixedGridScale"/>), hängt das Ergebnis als NEUEN Block an
    /// <see cref="GlobalMesh"/> an — der alte Block bleibt als toter, unreferenzierter Rest im Array
    /// stehen (unschädlich: <see cref="GlobalMesh"/> wird ausschließlich über
    /// <see cref="SurfaceGlobalMeshStartTriangle"/> je Fläche adressiert, kein Scan über das
    /// Gesamtarray). Bei Fehlschlag (Überlauf/Dedup/Constrain) bleiben alle drei Strukturen
    /// UNVERÄNDERT (alter, ggf. veralteter Schnappschuss) — kein Korrektheitsrisiko, da noch kein
    /// produktiver Leser existiert (Stufe 4s Cross-Check zeigte bereits, dass genau diese Staleness
    /// die Stitching-Erfolgsquote begrenzt — dieser Schritt behebt das für zukünftige Leser).
    /// </summary>
    private void RefreshSurfaceGlobalStructures(int surfaceIndex, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        var contour = SurfaceContours[surfaceIndex];
        var plane = SurfacePlanes[surfaceIndex];
        var pointIndices = contour.PointIndices;
        var edges = contour.Edges;

        if (pointIndices.Count < 3 || edges.Count < 3)
            return;

        bool flipAxisY = CalibrateAxisYFlip(plane, Centroid, plane.Normal);

        var globalToLocal = new Dictionary<int, int>(pointIndices.Count);
        var local2d = new List<Vector128<double>>(pointIndices.Count);
        foreach (int gi in pointIndices)
        {
            globalToLocal[gi] = local2d.Count;
            local2d.Add(ProjectToLocalFixedAxis(pointSpan[gi], Centroid, plane.Normal, GlobalAxis, flipAxisY));
        }

        if (!TryRebuildContourFromScratch(CollectionsMarshal.AsSpan(local2d), globalToLocal, edges,
                Vector128<double>.Zero, useFixed: true, out _, out var triangulation, out var vertexToGlobal)
            || triangulation is null)
        {
#if DEBUG
            Stufe5RefreshDiagnostics.RefreshFailed++;
#endif
            return;
        }

        var topology = triangulation.ExportTopology(vertexToGlobal);
        SurfaceTopologies[surfaceIndex] = topology;
        SurfaceGlobalMeshStartTriangle[surfaceIndex] = GlobalMesh.AppendTopology(topology);

        var coords = new Dictionary<int, Vector128<long>>(vertexToGlobal.Length);
        var triPoints = triangulation.Points;
        for (int i = 0; i < vertexToGlobal.Length; i++)
        {
            if (vertexToGlobal[i] >= 0)
                coords[vertexToGlobal[i]] = triPoints[i];
        }
        SurfaceLocalCoords2D[surfaceIndex] = coords;
        DebugEarlyNormal[surfaceIndex] = plane.Normal;

#if DEBUG
        Stufe5RefreshDiagnostics.RefreshSucceeded++;
#endif
    }

#if DEBUG
    /// <summary>Batch-Diagnose für <see cref="RefreshSurfaceGlobalStructures"/> (Design Break „Solid-weite Dreiecksstruktur" Stufe 5).</summary>
    public static class Stufe5RefreshDiagnostics
    {
        public static int RefreshSucceeded;
        public static int RefreshFailed;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 5 (GlobalMesh-Pflege bei Kontur-Mutation) ===");
            Console.WriteLine($"  Erfolgreich aktualisiert={RefreshSucceeded}, fehlgeschlagen (alter Stand bleibt)={RefreshFailed}");
        }
    }
#endif

#if DEBUG
    private void CrossCheckTriangulationEndgame(BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        foreach (int s in participants)
        {
            var topo = SurfaceTopologies[s];
            if (topo is null)
            {
                TriangulationEndgameDiagnostics.NoTopology++;
                continue;
            }

            if (!Topology2D.Indexed.Triangulation.TryRehost(topo, SurfacePlanes[s], Precision, pointSpan,
                    out var rehosted, out var min, out var scaleToDouble) || rehosted is null)
            {
                TriangulationEndgameDiagnostics.RehostFail++;
                continue;
            }

            if (!rehosted.TryGetBoundaryContour(Precision, min, scaleToDouble, requireUniformWinding: false,
                    out _, out var boundaryEdges, out _))
            {
                TriangulationEndgameDiagnostics.ContourFail++;
                continue;
            }

            var rehostedEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
            foreach (var edge in boundaryEdges)
            {
                rehostedEdges.Add(new OrientedEdge(topo.VertexToGlobal[edge.Source], topo.VertexToGlobal[edge.Target]));
            }

            TriangulationEndgameDiagnostics.Compared++;
            if (rehostedEdges.SetEquals(SurfaceContours[s].Edges))
                TriangulationEndgameDiagnostics.Identical++;
            else
                TriangulationEndgameDiagnostics.Mismatch++;
        }
    }

    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Solid-weite Dreiecksstruktur" Stufe 1): baut je Fläche
    /// ZWEIMAL unabhängig aus deren aktuellen Randpunkten (<see cref="SurfaceContours"/>[s]) eine
    /// frische Triangulation von Grund auf -- einmal mit der heutigen dynamischen
    /// <see cref="Topology2D.Indexed.Triangulation.TryDetermineGridScale"/> (eigenes Minimum als
    /// Ursprung), einmal mit der vorgeschlagenen festen Skala + globalem Schwerpunkt als Ursprung
    /// (<see cref="Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale"/>) -- und vergleicht,
    /// ob beide dieselbe Randkontur liefern. Beide Aufbauten sind reine Neuaufbauten (nicht die
    /// produktiv gepflegte Kontur selbst), daher rein additiv/lesend, kein Einfluss auf die Heilung.
    /// </summary>
    public static class FixedScaleEndgameDiagnostics
    {
        public static int Compared;
        public static int Identical;
        public static int Mismatch;
        public static int DynamicFailed;
        public static int FixedOverflowFallbackNeeded;
        public static int FixedFailedButDynamicSucceeded;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 1 Cross-Check (feste Skala + globaler Schwerpunkt) ===");
            Console.WriteLine($"  Verglichen={Compared}, identisch={Identical}, abweichend={Mismatch}");
            Console.WriteLine($"  Dynamischer Neuaufbau selbst fehlgeschlagen (nicht vergleichbar): {DynamicFailed}");
            Console.WriteLine($"  Feste Skala haette Ueberlauf-Fallback gebraucht: {FixedOverflowFallbackNeeded}");
            Console.WriteLine($"  Feste Skala fehlgeschlagen, obwohl dynamisch erfolgreich: {FixedFailedButDynamicSucceeded}");
        }
    }

    /// <summary>Siehe <see cref="FixedScaleEndgameDiagnostics"/> für den Zweck. Läuft am Ende von <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    private void CrossCheckFixedGridScale(BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        foreach (int s in participants)
        {
            var plane = SurfacePlanes[s];
            var contourPoints = SurfaceContours[s].PointIndices;
            var contourEdges = SurfaceContours[s].Edges;
            if (contourPoints.Count < 3 || contourEdges.Count < 3) continue;

            bool flipAxisY = CalibrateAxisYFlip(plane, Centroid, plane.Normal);

            var globalToLocal = new Dictionary<int, int>(contourPoints.Count);
            var local2dDyn = new List<Vector128<double>>(contourPoints.Count);
            var local2dFixed = new List<Vector128<double>>(contourPoints.Count);
            var localMin = Vector128.Create(double.MaxValue);
            foreach (int gi in contourPoints)
            {
                var pDyn = plane.ProjectToLocal(pointSpan[gi]);
                var pFixed = ProjectToLocalFixedAxis(pointSpan[gi], Centroid, plane.Normal, GlobalAxis, flipAxisY);
                globalToLocal[gi] = local2dDyn.Count;
                local2dDyn.Add(pDyn);
                local2dFixed.Add(pFixed);
                localMin = Vector128.Min(localMin, pDyn);
            }
            var local2dDynSpan = CollectionsMarshal.AsSpan(local2dDyn);
            var local2dFixedSpan = CollectionsMarshal.AsSpan(local2dFixed);

            if (!TryRebuildContourFromScratch(local2dDynSpan, globalToLocal, contourEdges, localMin,
                    useFixed: false, out var dynEdges))
            {
                FixedScaleEndgameDiagnostics.DynamicFailed++;
                continue;
            }

            // Fixierter Pfad projiziert bereits relativ zu Centroid+GlobalAxis -- Ursprung für die
            // Rasterung ist daher der Nullpunkt in DIESEM (schon zentrierten) Koordinatensystem.
            var fixedOrigin = Vector128<double>.Zero;
            if (!Topology2D.Indexed.Triangulation.TryDetermineFixedGridScale(local2dFixedSpan, fixedOrigin,
                    Precision.Decimals, out _, out _, out _, Precision.PointThreshold))
            {
                FixedScaleEndgameDiagnostics.FixedOverflowFallbackNeeded++;
                continue;
            }

            if (!TryRebuildContourFromScratch(local2dFixedSpan, globalToLocal, contourEdges, fixedOrigin,
                    useFixed: true, out var fixedEdges))
            {
                FixedScaleEndgameDiagnostics.FixedFailedButDynamicSucceeded++;
                continue;
            }

            FixedScaleEndgameDiagnostics.Compared++;
            if (dynEdges.SetEquals(fixedEdges))
                FixedScaleEndgameDiagnostics.Identical++;
            else
                FixedScaleEndgameDiagnostics.Mismatch++;
        }
    }

    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Solid-weite Dreiecksstruktur" Stufe 2): vergleicht die
    /// FRÜH (in <see cref="SurfaceBuilder.TryRepairSurface"/>, direkt nach dem ersten Aufbau einer
    /// Fläche, VOR Merge/D1-D7/Orientierung) in <see cref="SurfaceLocalCoords2D"/> persistierten festen
    /// 2D-Rasterkoordinaten gegen eine FRISCHE Neuberechnung am Ende von
    /// <see cref="FindHolesAndOrientSurfaces"/> (nach allen Mutationen) — für jeden Vertex, der in
    /// BEIDEN Ständen vorkommt. Stimmen beide überein, obwohl die Fläche zwischenzeitlich gemerged/
    /// synchronisiert/durch D1-D7 verändert worden sein kann, ist das der direkte Beleg, dass feste
    /// Skala + fixer Ursprung + fixe Achse tatsächlich KEINE erneute Projektion bei Punktset-Wachstum
    /// erzwingen (Kernversprechen von Stufe 1/1b, hier über die reale Pipeline statt nur synthetisch
    /// wie in Stufe 0 verifiziert). Abweichungen sind erwartbar, wenn sich die Ebenen-NORMALE der
    /// Fläche zwischenzeitlich änderte (Flip/Refit/Merge) — das ist eine echte geometrische Änderung,
    /// keine Instabilität von Stufe 1/1b. Rein additiv/lesend, kein Einfluss auf die Heilung.
    /// </summary>
    public static class Stufe2PersistenceDiagnostics
    {
        public static int SurfacesWithoutEarlySnapshot;
        public static int VerticesCompared;
        public static int VerticesStable;
        public static int VerticesChanged;
        public static int VerticesNewSincEarlySnapshot;
        public static int ChangedButNormalSame;
        public static int ChangedNormalDiffers;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 2 Cross-Check (Persistenz frueh vs. spaet) ===");
            Console.WriteLine($"  Flaechen ohne fruehen Schnappschuss (Skala-Ueberlauf beim ersten Aufbau): {SurfacesWithoutEarlySnapshot}");
            Console.WriteLine($"  Vertices verglichen={VerticesCompared}, stabil={VerticesStable}, geaendert={VerticesChanged}, neu seit frueh={VerticesNewSincEarlySnapshot}");
            Console.WriteLine($"  Davon geaendert MIT geaenderter Normale (erwartet)={ChangedNormalDiffers}, geaendert TROTZ gleicher Normale (Bug-Verdacht)={ChangedButNormalSame}");
        }
    }

    /// <summary>Siehe <see cref="Stufe2PersistenceDiagnostics"/> für den Zweck. Läuft am Ende von <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    private void CrossCheckFixedLocalCoordsPersistence(BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        var fixedScale = Vector128.Create(Math.Pow(10, Precision.Decimals));
        foreach (int s in participants)
        {
            var early = SurfaceLocalCoords2D[s];
            if (early is null)
            {
                Stufe2PersistenceDiagnostics.SurfacesWithoutEarlySnapshot++;
                continue;
            }

            var plane = SurfacePlanes[s];
            var contourPoints = SurfaceContours[s].PointIndices;
            bool flipAxisY = CalibrateAxisYFlip(plane, Centroid, plane.Normal);

            foreach (int gi in contourPoints)
            {
                if (!early.TryGetValue(gi, out var earlyGrid))
                {
                    Stufe2PersistenceDiagnostics.VerticesNewSincEarlySnapshot++;
                    continue;
                }

                var freshLocal2d = ProjectToLocalFixedAxis(pointSpan[gi], Centroid, plane.Normal, GlobalAxis, flipAxisY);
                var freshGrid = freshLocal2d.ToIntegerGrid(Vector128<double>.Zero, fixedScale);

                Stufe2PersistenceDiagnostics.VerticesCompared++;
                if (freshGrid.GetElement(0) == earlyGrid.GetElement(0) && freshGrid.GetElement(1) == earlyGrid.GetElement(1))
                    Stufe2PersistenceDiagnostics.VerticesStable++;
                else
                {
                    Stufe2PersistenceDiagnostics.VerticesChanged++;
                    // TEMPORAER (Stufe-2-Root-Cause, wieder entfernen): unterscheiden, ob die Ebenen-
                    // Normale sich zwischenzeitlich aenderte (erwartet, z. B. Merge) oder nicht (Bug-Verdacht).
                    var earlyNormal = DebugEarlyNormal[s];
                    double normalDot = Vector256.Dot(earlyNormal, plane.Normal);
                    if (normalDot > 0.999999)
                        Stufe2PersistenceDiagnostics.ChangedButNormalSame++;
                    else
                        Stufe2PersistenceDiagnostics.ChangedNormalDiffers++;
                }
            }
        }
    }

    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Solid-weite Dreiecksstruktur" Stufe 3): verifiziert für
    /// jede Fläche mit Topologie, dass ihr Block in <see cref="GlobalMesh"/> exakt der mechanischen
    /// Übersetzung von <see cref="SurfaceTopologies"/>[s] entspricht (lokale Vertex-Indizes → global
    /// via <c>VertexToGlobal</c>, Halbkanten-/Dreiecks-Referenzen um den Block-Offset verschoben) --
    /// reiner Selbstkonsistenz-Test von <see cref="Topology2D.Indexed.GlobalTriangleMesh.AppendTopology"/>,
    /// kein Vergleich gegen eine unabhängige zweite Quelle (die Übersetzung IST die einzige Quelle für
    /// den globalen Speicher). Rein additiv/lesend, kein Einfluss auf die Heilung.
    /// </summary>
    public static class GlobalMeshDiagnostics
    {
        public static int SurfacesCompared;
        public static int SurfacesIdentical;
        public static int SurfacesMismatch;
        public static int SurfacesWithoutTopology;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 3 Cross-Check (GlobalTriangleMesh) ===");
            Console.WriteLine($"  Flaechen ohne Topologie (uebersprungen): {SurfacesWithoutTopology}");
            Console.WriteLine($"  Flaechen verglichen={SurfacesCompared}, identisch={SurfacesIdentical}, abweichend={SurfacesMismatch}");
        }
    }

    /// <summary>Siehe <see cref="GlobalMeshDiagnostics"/> für den Zweck. Läuft am Ende von <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    private void CrossCheckGlobalTriangleMesh(BitSet participants)
    {
        foreach (int s in participants)
        {
            var topo = SurfaceTopologies[s];
            int start = SurfaceGlobalMeshStartTriangle[s];
            if (topo is null || start < 0)
            {
                GlobalMeshDiagnostics.SurfacesWithoutTopology++;
                continue;
            }

            bool ok = true;
            int edgeOffset = start * 3;

            for (int i = 0; i < topo.TriVerts.Length && ok; i++)
            {
                int localVertex = topo.TriVerts[i];
                int expectedGlobal = localVertex < 0 ? Topology2D.Indexed.GlobalTriangleMesh.GhostVertex : topo.VertexToGlobal[localVertex];
                if (GlobalMesh.TriVerts[edgeOffset + i] != expectedGlobal)
                    ok = false;
            }
            for (int i = 0; i < topo.TriOpp.Length && ok; i++)
            {
                if (GlobalMesh.TriOpp[edgeOffset + i] != topo.TriOpp[i] + edgeOffset)
                    ok = false;
            }
            if (ok)
            {
                foreach (int localFixedEdge in topo.FixedEdges)
                {
                    if (!GlobalMesh.FixedEdges.Contains(localFixedEdge + edgeOffset)) { ok = false; break; }
                }
            }
            if (ok)
            {
                foreach (int localDeletedTriangle in topo.DeletedTriangles)
                {
                    if (!GlobalMesh.DeletedTriangles.Contains(localDeletedTriangle + start)) { ok = false; break; }
                }
            }

            GlobalMeshDiagnostics.SurfacesCompared++;
            if (ok)
                GlobalMeshDiagnostics.SurfacesIdentical++;
            else
                GlobalMeshDiagnostics.SurfacesMismatch++;
        }
    }

    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Solid-weite Dreiecksstruktur" Stufe 4): prüft die
    /// mechanische Machbarkeit, Geisterdreieck-<see cref="Topology2D.Indexed.GlobalTriangleMesh.TriOpp"/>-
    /// Einträge an Flächengrenzen durch echte Cross-Surface-Twin-Verweise zu ersetzen — als Ersatz-
    /// Kandidat für die separate, koordinatenfreie <see cref="GlobalTriangleMesh"/>-Struktur. Nutzt die
    /// BEREITS von <see cref="GlobalTriangleMesh"/> etabliert-korrekte Nachbarschaft (<paramref name="mesh"/>,
    /// nach D1-D7-Synchronisation und Orientierungspropagation) als vertrauenswürdige Quelle "welche
    /// zwei physischen Kanten gehören zusammen" — Stufe 4 ERSETZT diese Synchronisationslogik NICHT
    /// (das bleibt Stufe 5), sondern testet nur, ob ihr ERGEBNIS sich auf die Geisterdreieck-Grenzen
    /// im gemeinsamen <see cref="GlobalMesh"/> abbilden lässt. Arbeitet auf einer KOPIE von
    /// <see cref="GlobalTriangleMesh.TriOpp"/> (rein additiv, keine Mutation des echten Speichers).
    /// </summary>
    public static class GhostStitchDiagnostics
    {
        public static int SurfacePairsSkippedNoTopology;
        public static int PhysicalEdgesConsidered;
        public static int LookupFailed;
        public static int AlreadyStitched;
        public static int Stitched;
        public static int SymmetryOk;
        public static int SymmetryBroken;
        public static int OwnContourEdgesChecked;
        public static int OwnContourEdgesFoundAsBoundary;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 4 Cross-Check (Geisterdreieck-Stitching) ===");
            Console.WriteLine($"  Uebersprungen (Flaeche ohne Topologie): {SurfacePairsSkippedNoTopology}");
            Console.WriteLine($"  Physische Randkanten betrachtet={PhysicalEdgesConsidered}, Lookup fehlgeschlagen={LookupFailed}, bereits verknuepft={AlreadyStitched}, erfolgreich verknuepft={Stitched}");
            Console.WriteLine($"  Symmetrie nach Verknuepfung: OK={SymmetryOk}, gebrochen={SymmetryBroken}");
            Console.WriteLine($"  Eigene Kontur-Kanten in Lookup gefunden: {OwnContourEdgesFoundAsBoundary}/{OwnContourEdgesChecked}");
        }
    }

    /// <summary>
    /// Baut eine Nachschlagetabelle „(globaler Ursprung, globales Ziel) → Halbkanten-Index" für alle
    /// ECHTEN Randkanten (fixierte Kontur-Kanten, siehe unten) im <see cref="GlobalMesh"/>-Block einer
    /// Fläche. Siehe <see cref="GhostStitchDiagnostics"/> für den Zweck.
    /// <para>
    /// Root-Cause-Korrektur (Stufe 5 Teil 2): ursprünglich wurde „Twin zeigt auf ein Geister-Dreieck"
    /// als Kriterium genutzt — das erkennt aber NUR den äußeren, an den unbeschränkten Rand grenzenden
    /// Perimeter, NICHT Loch-Ränder (T3/T5d fügen innere Ringe als Kontur-Bestandteil ein — deren Twin
    /// ist ein ECHTES Dreieck mit Winding-Number 0, kein Geister-Dreieck). Isolierter Test (ohne jeden
    /// Flächen-übergreifenden Vergleich) zeigte dadurch nur 63,8 % Trefferquote für die EIGENEN,
    /// aktuellen Kontur-Kanten einer Fläche — die eigentliche Ursache für Stufe 4s begrenzte
    /// Stitching-Quote, nicht primär GlobalMesh-Staleness. Korrektes, vollständiges Kriterium: JEDE
    /// fixierte Kante (<see cref="Topology2D.Indexed.GlobalTriangleMesh.FixedEdges"/>, in irgendeiner
    /// der beiden Richtungen — <c>TryConstrainSegmentSnapped</c> markiert nur EINE Richtung, siehe
    /// <c>Triangulation.MarkFixed</c>) ist eine Kontur-Kante, unabhängig davon ob äußerer Rand oder
    /// Loch — genau die Kanten, die ursprünglich über <c>contourEdges</c>/<c>candidateEdges</c>
    /// constraint wurden, nie eine interne Delaunay-Kante.
    /// </para>
    /// </summary>
    private Dictionary<(int, int), int> BuildBoundaryEdgeLookup(int blockStart, int triangleCount)
    {
        var result = new Dictionary<(int, int), int>();
        var triVerts = GlobalMesh.TriVerts;
        var triOpp = GlobalMesh.TriOpp;
        var fixedEdges = GlobalMesh.FixedEdges;
        int[] nextCorner = [1, 2, 0];

        int lastTriangle = blockStart + triangleCount;
        for (int t = blockStart; t < lastTriangle; t++)
        {
            int tb = t * 3;
            bool tIsGhost = triVerts[tb] < 0 || triVerts[tb + 1] < 0 || triVerts[tb + 2] < 0;
            if (tIsGhost) continue;

            for (int c = 0; c < 3; c++)
            {
                int e = tb + c;
                int twin = triOpp[e];
                if (!fixedEdges.Contains(e) && !fixedEdges.Contains(twin))
                    continue; // interne Delaunay-Kante, keine Kontur-Kante

                int origin = triVerts[e];
                int dest = triVerts[tb + nextCorner[c]];
                result[(origin, dest)] = e;
            }
        }
        return result;
    }

    private static bool TryFindBoundaryEdge(Dictionary<(int, int), int> lookup, int a, int b, out int edge)
    {
        if (lookup.TryGetValue((a, b), out edge)) return true;
        if (lookup.TryGetValue((b, a), out edge)) return true;
        return false;
    }

    /// <summary>Siehe <see cref="GhostStitchDiagnostics"/> für den Zweck. Läuft am Ende von <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    private void CrossCheckGhostStitching(BitSet participants, Topology2D.Indexed.GlobalTriangleMesh mesh)
    {
        var lookups = new Dictionary<int, Dictionary<(int, int), int>>();
        foreach (int s in participants)
        {
            int start = SurfaceGlobalMeshStartTriangle[s];
            var topo = SurfaceTopologies[s];
            if (start < 0 || topo is null)
            {
                GhostStitchDiagnostics.SurfacePairsSkippedNoTopology++;
                continue;
            }
            lookups[s] = BuildBoundaryEdgeLookup(start, topo.TriangleCount);

            // TEMPORAER (Stufe-5-Teil-2-Root-Cause, wieder entfernen): deckt die Lookup-Tabelle dieser
            // Flaeche ALLE ihre AKTUELLEN Kontur-Kanten ab? Testet isoliert (ohne HalfEdgeMesh), ob
            // GlobalMesh/BuildBoundaryEdgeLookup selbst hinter SurfaceContours[s].Edges zurueckbleibt.
            var ownEdges = SurfaceContours[s].Edges;
            foreach (var edge in ownEdges)
            {
                GhostStitchDiagnostics.OwnContourEdgesChecked++;
                if (TryFindBoundaryEdge(lookups[s], edge.Source, edge.Target, out _))
                    GhostStitchDiagnostics.OwnContourEdgesFoundAsBoundary++;
            }
        }

        var triOppCopy = new List<int>(GlobalMesh.TriOpp);
        var stitchedEdges = new BitSet();

        int heCount = mesh.HalfEdgeCount;
        for (int he = 0; he < heCount; he++)
        {
            int twin = mesh.Twin(he);
            if (twin < 0 || twin < he) continue; // nur einmal pro physischer Kante (deterministisch he < twin)

            int s1 = mesh.Surface(he);
            int s2 = mesh.Surface(twin);
            if (!lookups.TryGetValue(s1, out var lookup1) || !lookups.TryGetValue(s2, out var lookup2))
                continue;

            int src = mesh.Origin(he);
            int tgt = mesh.Origin(mesh.Next(he));

            if (!TryFindBoundaryEdge(lookup1, src, tgt, out int edge1) || !TryFindBoundaryEdge(lookup2, tgt, src, out int edge2))
            {
                GhostStitchDiagnostics.LookupFailed++;
                continue;
            }

            GhostStitchDiagnostics.PhysicalEdgesConsidered++;
            if (stitchedEdges.Contains(edge1) || stitchedEdges.Contains(edge2))
            {
                GhostStitchDiagnostics.AlreadyStitched++;
                continue;
            }

            triOppCopy[edge1] = edge2;
            triOppCopy[edge2] = edge1;
            stitchedEdges.Add(edge1);
            stitchedEdges.Add(edge2);
            GhostStitchDiagnostics.Stitched++;
        }

        bool allSymmetric = true;
        foreach (int e in stitchedEdges)
        {
            if (triOppCopy[triOppCopy[e]] != e) { allSymmetric = false; break; }
        }
        if (stitchedEdges.Count > 0)
        {
            if (allSymmetric)
                GhostStitchDiagnostics.SymmetryOk++;
            else
                GhostStitchDiagnostics.SymmetryBroken++;
        }
    }

    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Solid-weite Dreiecksstruktur" Stufe 5, Vorstufe): berechnet
    /// die Flächen-Adjazenz UNABHÄNGIG von <see cref="GlobalTriangleMesh"/> — direkt aus den globalen
    /// Randkanten-Vertex-Paaren im gemeinsamen <see cref="GlobalMesh"/> (dasselbe Gruppierungsprinzip
    /// wie <c>HalfEdgeMesh.AssignTwinsAndVertexRefs</c>: Kanten nach ungeordnetem globalen Vertex-Paar
    /// gruppiert, 1 Eigentümer = offener Rand, 2 Eigentümer = Twin-Kandidat, ≥3 = Non-Manifold-Fund).
    /// Anders als <see cref="CrossCheckGhostStitching"/>, das seine Stitch-Kandidaten AUS
    /// <c>mesh.Twin()</c> ableitet (also nur spiegelt), ist dies die erste wirklich UNABHÄNGIGE
    /// Berechnung — Voraussetzung, um <see cref="GlobalTriangleMesh"/> in Stufe 5 produktiv zu ersetzen.
    /// Bekannte Erwartungsabweichung: <see cref="GlobalTriangleMesh"/> arbeitet auf dem Zustand VOR der
    /// D1-D7-Synchronisation dieses Laufs, während <see cref="GlobalMesh"/> (via
    /// <see cref="RefreshSurfaceGlobalStructures"/>) den Zustand NACH jeder Mutation widerspiegelt —
    /// Abweichungen sind daher zu erwarten und werden gezählt, nicht als Fehler behandelt.
    /// </summary>
    public static class IndependentAdjacencyDiagnostics
    {
        public static int SurfacesSkippedNoTopology;
        public static int Keys;
        public static int BoundaryOnly;
        public static int TwoOwners;
        public static int NonManifold;
        public static int TwoOwnersMatchingMesh;
        public static int TwoOwnersMismatch;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 5 Cross-Check (unabhaengige Adjazenz) ===");
            Console.WriteLine($"  Uebersprungen (Flaeche ohne Topologie): {SurfacesSkippedNoTopology}");
            Console.WriteLine($"  Schluessel gesamt={Keys}, nur Rand(1)={BoundaryOnly}, Twin-Kandidat(2)={TwoOwners}, Non-Manifold(>=3)={NonManifold}");
            Console.WriteLine($"  Twin-Kandidaten vs. HalfEdgeMesh: uebereinstimmend={TwoOwnersMatchingMesh}, abweichend={TwoOwnersMismatch}");
        }
    }

    /// <summary>
    /// Zielgerichteter Cross-Check (Design Break „Solid-weite Dreiecksstruktur" Stufe 5): vergleicht
    /// die Anzahl echter offener Randkanten (nach D1-D7-Synchronisation und Orientierungspropagation)
    /// zwischen dem heutigen produktiven Pfad (<c>boundary.Count</c>, aus <see cref="GlobalTriangleMesh"/>
    /// abgeleitet, siehe Aufrufstelle) und der unabhängigen <see cref="GlobalMesh"/>-Berechnung
    /// (Schlüssel mit genau einem Eigentümer in <see cref="BuildIndependentAdjacency"/>). Näher am
    /// tatsächlichen produktiven Konsumenten als <see cref="IndependentAdjacencyDiagnostics"/> (das
    /// vergleicht rohe Twin-Paare, nicht das nach Propagation resultierende offene Randkanten-Set).
    /// </summary>
    public static class IndependentBoundaryDiagnostics
    {
        public static int Calls;
        public static int Matches;
        public static int Mismatch;
        public static int MeshBoundaryTotal;
        public static int IndependentBoundaryTotal;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Solid-weite Dreiecksstruktur Stufe 5 Cross-Check (offene Randkanten-Anzahl) ===");
            Console.WriteLine($"  Aufrufe={Calls}, uebereinstimmend={Matches}, abweichend={Mismatch}");
            Console.WriteLine($"  Randkanten gesamt: HalfEdgeMesh={MeshBoundaryTotal}, unabhaengig (GlobalMesh)={IndependentBoundaryTotal}");
        }
    }

    /// <summary>Siehe <see cref="IndependentBoundaryDiagnostics"/> für den Zweck.</summary>
    private void CrossCheckIndependentBoundaryAggregate(BitSet participants, int meshBoundaryCount)
    {
        var independent = BuildIndependentAdjacency(participants, out _);
        int independentBoundaryCount = 0;
        foreach (var (_, owners) in independent)
        {
            if (owners.Count == 1)
                independentBoundaryCount++;
        }

        IndependentBoundaryDiagnostics.Calls++;
        IndependentBoundaryDiagnostics.MeshBoundaryTotal += meshBoundaryCount;
        IndependentBoundaryDiagnostics.IndependentBoundaryTotal += independentBoundaryCount;
        if (independentBoundaryCount == meshBoundaryCount)
            IndependentBoundaryDiagnostics.Matches++;
        else
            IndependentBoundaryDiagnostics.Mismatch++;
    }

    /// <summary>Gruppiert alle fixierten Randkanten aller <paramref name="participants"/>-Flächen im
    /// gemeinsamen <see cref="GlobalMesh"/> nach ungeordnetem globalen Vertex-Paar. Siehe
    /// <see cref="IndependentAdjacencyDiagnostics"/> für den Zweck.</summary>
    private Dictionary<(int, int), List<(int Surface, int Edge)>> BuildIndependentAdjacency(BitSet participants, out int skippedSurfaces)
    {
        var keyToOwners = new Dictionary<(int, int), List<(int Surface, int Edge)>>();
        skippedSurfaces = 0;
        var triVerts = GlobalMesh.TriVerts;
        var triOpp = GlobalMesh.TriOpp;
        var fixedEdges = GlobalMesh.FixedEdges;
        int[] nextCorner = [1, 2, 0];

        foreach (int s in participants)
        {
            int start = SurfaceGlobalMeshStartTriangle[s];
            var topo = SurfaceTopologies[s];
            if (start < 0 || topo is null)
            {
                skippedSurfaces++;
                continue;
            }

            int lastTriangle = start + topo.TriangleCount;
            for (int t = start; t < lastTriangle; t++)
            {
                int tb = t * 3;
                bool tIsGhost = triVerts[tb] < 0 || triVerts[tb + 1] < 0 || triVerts[tb + 2] < 0;
                if (tIsGhost) continue;

                for (int c = 0; c < 3; c++)
                {
                    int e = tb + c;
                    int twin = triOpp[e];
                    if (!fixedEdges.Contains(e) && !fixedEdges.Contains(twin))
                        continue; // interne Delaunay-Kante, keine Kontur-Kante

                    // Loch-Ränder haben ZWEI reale (nicht-Geister-) Dreiecke, die dieselbe physische
                    // Kante von beiden Seiten sehen (Außen- und Loch-Innenseite, siehe
                    // BuildBoundaryEdgeLookup-Doku) — ohne Dedup würde das dieselbe physische Kante
                    // doppelt als "Eigentümer" zählen und fälschlich Non-Manifold vortäuschen. Am
                    // unbeschränkten Rand dagegen ist die Gegenseite ein echtes Geister-Dreieck, das
                    // nie separat iteriert wird — dort greift KEIN Dedup (sonst ginge die einzige
                    // Randkanten-Angabe je nach zufälliger Slot-Reihenfolge verloren).
                    int twinTriangle = twin / 3;
                    int twb = twinTriangle * 3;
                    bool twinIsGhost = triVerts[twb] < 0 || triVerts[twb + 1] < 0 || triVerts[twb + 2] < 0;
                    if (!twinIsGhost && twin < e)
                        continue;

                    int a = triVerts[e];
                    int b = triVerts[tb + nextCorner[c]];
                    var key = a < b ? (a, b) : (b, a);
                    if (!keyToOwners.TryGetValue(key, out var list))
                    {
                        list = [];
                        keyToOwners[key] = list;
                    }
                    list.Add((s, e));
                }
            }
        }
        return keyToOwners;
    }

    /// <summary>Siehe <see cref="IndependentAdjacencyDiagnostics"/> für den Zweck. Läuft am Ende von <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    private void CrossCheckIndependentAdjacency(BitSet participants, Topology2D.Indexed.GlobalTriangleMesh mesh)
    {
        var independent = BuildIndependentAdjacency(participants, out int skipped);
        IndependentAdjacencyDiagnostics.SurfacesSkippedNoTopology += skipped;

        // Referenz-Gruppierung direkt aus HalfEdgeMesh, nach demselben Prinzip wie dessen eigene
        // AssignTwinsAndVertexRefs (privat) — hier unabhaengig ueber die oeffentliche API nachgebaut,
        // rein zu Vergleichszwecken (mutiert mesh nicht).
        var meshKeyToOwners = new Dictionary<(int, int), List<int>>();
        int heCount = mesh.HalfEdgeCount;
        for (int he = 0; he < heCount; he++)
        {
            int a = mesh.Origin(he);
            int b = mesh.Origin(mesh.Next(he));
            var key = a < b ? (a, b) : (b, a);
            if (!meshKeyToOwners.TryGetValue(key, out var list))
            {
                list = [];
                meshKeyToOwners[key] = list;
            }
            list.Add(mesh.Surface(he));
        }

        foreach (var (key, owners) in independent)
        {
            IndependentAdjacencyDiagnostics.Keys++;
            if (owners.Count == 1)
            {
                IndependentAdjacencyDiagnostics.BoundaryOnly++;
                continue;
            }
            if (owners.Count >= 3)
            {
                IndependentAdjacencyDiagnostics.NonManifold++;
                continue;
            }

            IndependentAdjacencyDiagnostics.TwoOwners++;
            if (meshKeyToOwners.TryGetValue(key, out var meshOwners) && meshOwners.Count == 2)
            {
                var a1 = owners[0].Surface;
                var a2 = owners[1].Surface;
                bool matches = (meshOwners[0] == a1 && meshOwners[1] == a2) || (meshOwners[0] == a2 && meshOwners[1] == a1);
                if (matches)
                    IndependentAdjacencyDiagnostics.TwoOwnersMatchingMesh++;
                else
                    IndependentAdjacencyDiagnostics.TwoOwnersMismatch++;
            }
            else
            {
                IndependentAdjacencyDiagnostics.TwoOwnersMismatch++;
            }
        }
    }

    /// <summary>Temporäre Batch-Diagnose zur Kategorisierung der Fehlschlagsursachen in <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    public static class Diagnostics
    {
        public static int PreCheck;
        public static int AdjacencyConflict;
        public static int PropagationConflict;
        public static int PropagationConflictResolved;
        public static int SynchronizeCollinearPointsChanged;
        public static int RedundantSyntheticEdgeResolved;
        public static int RingFinderFail;
        public static int PlaneFail;
        public static int LeftoverEdgesAtEnd;
        public static int SuccessViaRings;
        public static int ShortPinchEdgeCollapsed;
        public static int ShortPinchMeshBuildFailed;
        public static int RedundantSyntheticEdgeMeshBuildFailed;
        public static int NonManifoldEdgeMergeCandidate;
        public static int NonManifoldEdgePinch;
        public static int EdgePinchLenBucket0;
        public static int EdgePinchLenBucket1;
        public static int EdgePinchLenBucket2;
        public static int EdgePinchLenBucket3;
        public static int EdgePinchLenBucket4;
        public static int EdgePinchLenBucket5;
        public static int NonManifoldVertexPinch;
        public static int VertexPinchResolved;
        public static int VertexPinchUnresolved;
        public static int LongPinchResolved;
        public static int LongPinchMeshBuildFailed;
        public static int RingAssignmentViaTriangulation;
        public static int RingAssignmentViaFallback;
        public static int NewSurfaceViaTriangulation;
        public static int NewSurfaceViaFallback;
        public static int ComponentAssignmentResolved;
        public static int ComponentAssignmentFallback;

        public static void PrintSummary()
        {
            Console.WriteLine("=== FindHolesAndOrientSurfaces Diagnostics ===");
            Console.WriteLine($"  PreCheck (grounds/walls/roofs Mindestanzahl): {PreCheck}");
            Console.WriteLine($"  Adjacency-Konflikt: {AdjacencyConflict}");
            Console.WriteLine($"  Propagation-Konflikt (BFS-Rückkante inkonsistent): {PropagationConflict}");
            Console.WriteLine($"  Propagation-Konflikt per Synthetic-Point-Revert aufgelöst (D7): {PropagationConflictResolved}");
            Console.WriteLine($"  SynchronizeCollinearPoints hat mind. 1x etwas geändert (Parts): {SynchronizeCollinearPointsChanged}");
            Console.WriteLine($"  Redundante Synthetic-Edge per D2 aufgelöst (Kanten): {RedundantSyntheticEdgeResolved}, Mesh-Aufbau fehlgeschlagen: {RedundantSyntheticEdgeMeshBuildFailed}");
            Console.WriteLine($"  RingFinder fehlgeschlagen: {RingFinderFail}");
            Console.WriteLine($"  Plane-Erstellung für neue Dachfläche fehlgeschlagen: {PlaneFail}");
            Console.WriteLine($"  Übrig gebliebene Kanten am Ende (nicht alle Ringe zugeordnet): {LeftoverEdgesAtEnd}");
            Console.WriteLine($"  Erfolgreich über Ring-Verarbeitung: {SuccessViaRings}");
            Console.WriteLine($"  Kurze Kanten-Pinches per Punktkollaps aufgelöst (D4): {ShortPinchEdgeCollapsed}, Mesh-Aufbau fehlgeschlagen: {ShortPinchMeshBuildFailed}");
            Console.WriteLine($"  Non-Manifold-Klassifikation: Kante-Merge-Kandidat={NonManifoldEdgeMergeCandidate}, Kante-Pinch={NonManifoldEdgePinch}, Vertex-Pinch={NonManifoldVertexPinch}");
            Console.WriteLine($"  Kante-Pinch Längenverteilung: <5cm={EdgePinchLenBucket0}, 5-10cm={EdgePinchLenBucket1}, 10-20cm={EdgePinchLenBucket2}, 20-50cm={EdgePinchLenBucket3}, 50cm-1m={EdgePinchLenBucket4}, >1m={EdgePinchLenBucket5}");
            Console.WriteLine($"  Vertex-Pinch-Auflösung (D3): aufgelöst={VertexPinchResolved}, nicht eindeutig auflösbar={VertexPinchUnresolved}");
            Console.WriteLine($"  Lange Kanten-Pinches per Ebenenschnitt aufgelöst (D6): {LongPinchResolved}, Mesh-Aufbau fehlgeschlagen: {LongPinchMeshBuildFailed}");
            Console.WriteLine($"  Ring-Zuordnung (T3): via Triangulation={RingAssignmentViaTriangulation}, via XOR-Toggle-Fallback={RingAssignmentViaFallback}");
            Console.WriteLine($"  Neue Surface (T4): via Triangulation={NewSurfaceViaTriangulation}, via rohem Fallback={NewSurfaceViaFallback}");
            Console.WriteLine($"  Komponenten-Zuordnung zu bestehender Flaeche (T5d): aufgeloest={ComponentAssignmentResolved}, Fallback auf D3+RingFinder+T3={ComponentAssignmentFallback}");
        }
    }
#endif

    /// <summary>
    /// Baut die Owner-Map „welche Kante (ungerichtetes Punktpaar) gehört zu welchen Surfaces" aus
    /// <c>SurfaceContours[s].Edges</c> aller <paramref name="participants"/> — derselbe Aufbau, den
    /// <see cref="ClassifyNonManifoldEdges"/>, <see cref="TryFindNonManifoldPair"/>,
    /// <see cref="TryResolveRedundantSyntheticEdges"/> (D2), <see cref="TryCollapseShortPinchEdges"/>
    /// (D4) und <see cref="TryResolveLongPinchEdges"/> (D6) bislang unabhängig neu geschrieben haben
    /// (Design Break Schritt 8). Kein Caching über Aufrufe hinweg möglich — <c>SurfaceContours</c>
    /// mutiert zwischen den Aufrufstellen (D2 vor D4 vor D6 vor der Adjazenzprüfung), jeder Aufruf
    /// muss daher frisch bauen; dies ist eine reine Extraktion identischen Codes, kein Cache.
    /// </summary>
    private Dictionary<(int, int), List<int>> BuildEdgeOwnerMap(BitSet participants)
    {
        var edgeOwners = new Dictionary<(int, int), List<int>>();
        foreach (int s in participants)
        {
            foreach (var edge in SurfaceContours[s].Edges)
            {
                var key = edge.Source < edge.Target ? (edge.Source, edge.Target) : (edge.Target, edge.Source);
                if (!edgeOwners.TryGetValue(key, out var owners))
                {
                    owners = new List<int>(2);
                    edgeOwners[key] = owners;
                }
                if (!owners.Contains(s))
                    owners.Add(s);
            }
        }
        return edgeOwners;
    }

#if DEBUG
    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Vollständige Halbkantenumstellung", Schritt N1): führt
    /// dieselbe Mutation PARALLEL auf einem frisch aus der aktuellen <see cref="SurfaceContour"/>
    /// gebauten Ein-Surface-<see cref="GlobalTriangleMesh"/> aus (über <see cref="BeginCrossCheck"/>, VOR
    /// der produktiven Mutation) und vergleicht danach (<see cref="EndCrossCheck"/>) das Mesh-Ergebnis
    /// mit dem tatsächlichen, von D2/D4/D6 produzierten <see cref="SurfaceContour.Edges"/>. Rein
    /// additiv/lesend, kein Einfluss auf die produktive Heilung.
    /// </summary>
    public static class HalfEdgeMeshMutationDiagnostics
    {
        public static int BuildFailed;
        private static readonly Dictionary<string, (int Compared, int Identical, int Mismatch)> _byKind = [];

        public static void Record(string kind, bool matched)
        {
            _byKind.TryGetValue(kind, out var entry);
            entry.Compared++;
            if (matched) entry.Identical++;
            else entry.Mismatch++;
            _byKind[kind] = entry;
        }

        public static void PrintSummary()
        {
            Console.WriteLine("=== HalfEdgeMesh Mutationsprimitive Cross-Check (Design Break N1) ===");
            Console.WriteLine($"  Mesh-Aufbau gescheitert: {BuildFailed}");
            foreach (var (kind, (compared, identical, mismatch)) in _byKind)
                Console.WriteLine($"  {kind}: verglichen={compared}, identisch={identical}, abweichend={mismatch}");
        }
    }

    /// <summary>Baut ein Ein-Surface-<see cref="GlobalTriangleMesh"/> aus dem AKTUELLEN (Vor-Mutations-)Zustand von <paramref name="surfaceIndex"/> und wendet <paramref name="mutate"/> darauf an.</summary>
    private Topology2D.Indexed.GlobalTriangleMesh? BeginCrossCheck(int surfaceIndex, Action<Topology2D.Indexed.GlobalTriangleMesh> mutate)
    {
        var participants = new BitSet();
        participants.Add(surfaceIndex);
        if (!Topology2D.Indexed.GlobalTriangleMesh.TryBuild(this, participants, out var mesh, out _) || mesh is null)
        {
            HalfEdgeMeshMutationDiagnostics.BuildFailed++;
            return null;
        }
        mutate(mesh);
        return mesh;
    }

    /// <summary>Vergleicht das mutierte Mesh (aus <see cref="BeginCrossCheck"/>) mit dem inzwischen produktiv mutierten <see cref="SurfaceContour.Edges"/> derselben Surface.</summary>
    private void EndCrossCheck(string kind, Topology2D.Indexed.GlobalTriangleMesh? mesh, int surfaceIndex)
    {
        if (mesh is null)
            return;

        var meshEdges = new HashSet<OrientedEdge>();
        if (mesh.TryGetSurfaceRings(surfaceIndex, out var globalIndices, out var ringOffsets))
        {
            for (int r = 0; r < ringOffsets.Count - 1; r++)
            {
                int start = ringOffsets[r];
                int end = ringOffsets[r + 1];
                for (int i = start; i < end; i++)
                    meshEdges.Add(new OrientedEdge(globalIndices[i], globalIndices[i + 1 == end ? start : i + 1]));
            }
        }
        HalfEdgeMeshMutationDiagnostics.Record(kind, meshEdges.SetEquals(SurfaceContours[surfaceIndex].Edges));
    }

    /// <summary>
    /// Cross-Check-Diagnose (Design Break „Vollständige Halbkantenumstellung", Schritt N2): vergleicht
    /// <see cref="GlobalTriangleMesh.NonManifoldGroups"/> (bereits beim Mesh-Aufbau ermittelt) mit den
    /// &gt;2-Owner-Einträgen aus <see cref="BuildEdgeOwnerMap"/> (unabhängig aus
    /// <c>SurfaceContours[s].Edges</c> ermittelt) — beide MÜSSEN dieselben Vertex-Paare mit
    /// derselben Owner-Menge liefern, da sie dieselbe zugrunde liegende Datenquelle beschreiben.
    /// </summary>
    public static class NonManifoldGroupDiagnostics
    {
        public static int Compared, Identical, Mismatch;

        public static void PrintSummary()
        {
            Console.WriteLine("=== HalfEdgeMesh.NonManifoldGroups Cross-Check (Design Break N2) ===");
            Console.WriteLine($"  verglichen={Compared}, identisch={Identical}, abweichend={Mismatch}");
        }
    }

    private void CrossCheckNonManifoldGroups(Topology2D.Indexed.GlobalTriangleMesh mesh, BitSet participants)
    {
        var edgeOwners = BuildEdgeOwnerMap(participants);
        var expected = new Dictionary<(int, int), HashSet<int>>();
        foreach (var (key, owners) in edgeOwners)
        {
            if (owners.Count > 2)
                expected[key] = [.. owners];
        }

        var actual = new Dictionary<(int, int), HashSet<int>>();
        foreach (var group in mesh.NonManifoldGroups)
            actual[(group.VertexA, group.VertexB)] = [.. group.OwnerSurfaces];

        NonManifoldGroupDiagnostics.Compared++;
        bool identical = expected.Count == actual.Count;
        if (identical)
        {
            foreach (var (key, owners) in expected)
            {
                if (!actual.TryGetValue(key, out var actualOwners) || !owners.SetEquals(actualOwners))
                {
                    identical = false;
                    break;
                }
            }
        }
        if (identical)
            NonManifoldGroupDiagnostics.Identical++;
        else
            NonManifoldGroupDiagnostics.Mismatch++;
    }

    /// <summary>
    /// Klassifiziert, bei einer Kante mit mehr als zwei Ownern (echter Non-Manifold-Fund, von
    /// <see cref="GlobalTriangleMesh.TryBuild"/> als Non-Manifold-Halbkante erkannt), ob unter den Ownern
    /// ein koplanares Paar existiert (Diederwinkel-Cosinus ≥ 0.7071, dieselbe Schwelle wie
    /// <see cref="MergeSurfaces"/>) — dann wäre die Kante durch Verschmelzen der beiden Flächen
    /// interior zu machen (Merge-Kandidat) — oder ob alle Owner-Paare echt verschieden orientiert
    /// sind (echter Pinch, nur durch Splitten in mehrere Solids auflösbar). Rein additive
    /// Diagnose-Zählung, sieht (anders als das Mesh) alle Owner pro Kante, nicht nur die ersten zwei.
    /// </summary>
    private void ClassifyNonManifoldEdges(BitSet participants)
    {
        var edgeOwners = BuildEdgeOwnerMap(participants);

        foreach (var (key, owners) in edgeOwners)
        {
            if (owners.Count <= 2)
                continue;

            bool coplanarPairFound = false;
            for (int i = 0; i < owners.Count && !coplanarPairFound; i++)
            {
                var planeA = SurfacePlanes[owners[i]];
                for (int j = i + 1; j < owners.Count; j++)
                {
                    if (planeA.DiHedralAngleCosTo(SurfacePlanes[owners[j]]) >= 0.7071)
                    {
                        coplanarPairFound = true;
                        break;
                    }
                }
            }

            if (coplanarPairFound)
                Diagnostics.NonManifoldEdgeMergeCandidate++;
            else
            {
                Diagnostics.NonManifoldEdgePinch++;
                var p1 = Points[key.Item1] + Anchor;
                var p2 = Points[key.Item2] + Anchor;
                var d = p2 - p1;
                double len = Math.Sqrt(d.GetElement(0) * d.GetElement(0) + d.GetElement(1) * d.GetElement(1) + d.GetElement(2) * d.GetElement(2));
                if (len < 0.05) Diagnostics.EdgePinchLenBucket0++;
                else if (len < 0.10) Diagnostics.EdgePinchLenBucket1++;
                else if (len < 0.20) Diagnostics.EdgePinchLenBucket2++;
                else if (len < 0.50) Diagnostics.EdgePinchLenBucket3++;
                else if (len < 1.00) Diagnostics.EdgePinchLenBucket4++;
                else Diagnostics.EdgePinchLenBucket5++;
            }
        }
    }

    /// <summary>
    /// Klassifiziert übrig gebliebene, von <see cref="RingFinder.TryExtractSafeRings"/> bewusst nicht
    /// extrahierte Randkanten (<paramref name="leftoverBoundary"/>): ein Vertex, an dem mehr als zwei
    /// dieser Kanten enden bzw. beginnen, ist ein Berührpunkt zweier sonst getrennter Randschleifen
    /// (Vertex-Pinch) — <see cref="RingFinder"/> lehnt das korrekt ab, statt eine der beiden
    /// Schleifen zu erraten. Rein additive Diagnose-Zählung, kein Zustand wird verändert.
    /// </summary>
    private void ClassifyNonManifoldVertices(BoundaryGraph leftoverBoundary)
    {
        foreach (int vertex in leftoverBoundary.TouchedVertices)
        {
            if (leftoverBoundary.Degree(vertex) > 2)
                Diagnostics.NonManifoldVertexPinch++;
        }
    }
#endif

    /// <summary>
    /// Wiederholt <see cref="TrySeparatePinchLoopsPass"/> bis zu einem Fixpunkt (gleiches Muster wie
    /// <see cref="SynchronizeCollinearPoints"/>): ein einzelner Durchlauf verwendet einen EINMALIGEN
    /// Grad-Snapshot der Restkanten für alle darin gefundenen Pinch-Vertices — löst der Durchlauf
    /// einen Vertex A auf, dessen Nachbar-Vertex B im selben Snapshot noch als blockierend galt,
    /// bleibt B trotzdem unangetastet (der Snapshot ist eingefroren). Bei mehreren benachbarten/
    /// verketteten Pinch-Punkten (z. B. mehrere Dachgauben nahe beieinander) löst ein erneuter
    /// Durchlauf mit frischem Snapshot solche vormals blockierten Vertices dann auf. Terminiert
    /// garantiert: jeder Durchlauf, der Fortschritt meldet, hat mindestens einen Vertex endgültig
    /// aufgelöst (monoton sinkende Zahl verbleibender Pinch-Vertices); <c>guard</c> ist reine
    /// Sicherheitsobergrenze.
    /// </summary>
    private void TrySeparatePinchLoops(BoundaryGraph boundary)
    {
        int guard = boundary.Count + 4;
        while (TrySeparatePinchLoopsPass(boundary) && guard-- > 0)
        {
            // Nächster Durchlauf: TrySeparatePinchLoopsPass baut degree/outBySource aus dem jetzt
            // bereits mutierten Boundary-Stand neu auf — vormals blockierte Vertices (deren
            // blockierender Nachbar inzwischen aufgelöst wurde) können jetzt gelingen.
        }
    }

    /// <summary>
    /// Ein einzelner Durchlauf: löst Vertex-Pinches in den übrig gebliebenen Randkanten
    /// (<paramref name="boundary"/>) auf, bevor <see cref="RingFinder.TryExtractSafeRings"/>
    /// aufgerufen wird: an einem Vertex mit Grad > 2 berühren sich mehrere sonst getrennte
    /// Randschleifen im selben 3D-Punkt (z. B. eine Dachgaube, die nur an ihren Eckpunkten die
    /// Hauptdachfläche berührt) — <see cref="RingFinder"/> lehnt das dort korrekt ab, statt eine der
    /// Schleifen zu erraten. Für jede so beteiligte Schleife außer einer wird der Pinch-Vertex auf
    /// einen neuen, koordinatengleichen Punkt dupliziert (reine Index-Duplizierung, keine neue
    /// Geometrie); danach hat der ursprüngliche Vertex überall Grad ≤ 2, und die nachfolgende,
    /// unveränderte Ring-zu-Fläche-Zuordnung (inkl. Loch-Bildung in der Trägerfläche, siehe unten)
    /// kann jede Schleife eigenständig verarbeiten. Rein additiv/opportunistisch: kann eine Schleife
    /// nicht eindeutig verfolgt werden (z. B. weil sie durch einen weiteren, noch unbehandelten
    /// Pinch-Vertex läuft), bleibt der betroffene Vertex in DIESEM Durchlauf unangetastet — ein
    /// Folgedurchlauf (<see cref="TrySeparatePinchLoops"/>) kann ihn lösen, sobald der blockierende
    /// Nachbar aufgelöst ist; bleibt er auch dann blockiert, greift der bisherige Fehlerpfad
    /// (<c>LeftoverEdgesAtEnd</c>) unverändert, kein Korrektheitsrisiko gegenüber dem Verhalten vor
    /// diesem Schritt. Liefert <c>true</c>, wenn in diesem Durchlauf mindestens ein Vertex aufgelöst
    /// wurde (Signal für <see cref="TrySeparatePinchLoops"/>, einen weiteren Durchlauf zu versuchen).
    /// Baut dazu weiterhin einen EIGENEN, für diesen Durchlauf eingefrorenen Grad-Snapshot
    /// (<c>degree</c>/<c>outBySource</c>) — bewusst unverändert gegenüber vor Design Break Schritt 7
    /// (siehe Doc-Kommentar oben): nur die Quelle (<paramref name="boundary"/> statt einem losen
    /// Dictionary) und das Mutationsziel ändern sich, nicht diese Snapshot-Semantik.
    /// </summary>
    private bool TrySeparatePinchLoopsPass(BoundaryGraph boundary)
    {
        var degree = new Dictionary<int, int>();
        var outBySource = new Dictionary<int, List<OrientedEdge>>();
        foreach (var edge in boundary.Entries.Keys)
        {
            degree.TryGetValue(edge.Source, out int s);
            degree[edge.Source] = s + 1;
            degree.TryGetValue(edge.Target, out int t);
            degree[edge.Target] = t + 1;

            if (!outBySource.TryGetValue(edge.Source, out var list))
            {
                list = new List<OrientedEdge>(2);
                outBySource[edge.Source] = list;
            }
            list.Add(edge);
        }

        bool anyResolved = false;
        foreach (var (vertex, vertexDegree) in degree)
        {
            if (vertexDegree <= 2)
                continue;
            if (!outBySource.TryGetValue(vertex, out var outgoing) || outgoing.Count < 2)
                continue;

            // Kanonische Reihenfolge statt Dictionary-Enumerationsreihenfolge von `edges` (die je
            // nach Aufbauweg — Rescan über SurfaceContours[s].Edges vs. HalfEdgeMesh-Halbkanten,
            // Design Break M5 — unterschiedlich ist): welche Kante als "behalten" (Index 0, s. u.)
            // gilt und welche über TryTraceLoop separiert werden, muss unabhängig davon reproduzierbar
            // sein. Sortierung nach Target-Index ist ein beliebiges, aber festes Kriterium.
            outgoing.Sort(static (a, b) => a.Target.CompareTo(b.Target));

            // Für alle bis auf eine der ausgehenden Kanten die zugehörige Schleife bis zurück zum
            // Vertex verfolgen. Erst wenn ALLE Schleifen sauber (ohne fremden, noch unbehandelten
            // Pinch-Vertex) verfolgt werden konnten, werden die Duplizierungen tatsächlich angewendet
            // — sonst bleibt dieser Vertex unangetastet (siehe Zusammenfassung oben).
            var traces = new List<List<OrientedEdge>>(outgoing.Count - 1);
            bool safe = true;
            for (int k = 1; k < outgoing.Count; k++)
            {
                if (!TryTraceLoop(outgoing[k], vertex, degree, outBySource, out var loopEdges))
                {
                    safe = false;
                    break;
                }
                traces.Add(loopEdges);
            }

            if (!safe)
            {
#if DEBUG
                Diagnostics.VertexPinchUnresolved++;
#endif
                continue;
            }

#if DEBUG
            Diagnostics.VertexPinchResolved++;
#endif
            anyResolved = true;
            foreach (var loopEdges in traces)
            {
                int newIndex = Points.Count;
                Points.Add(Points[vertex]);
                PointSurfaces.Add(new BitSet());

                var firstOld = loopEdges[0];
                boundary.Remove(firstOld, out int ownerFirst);
                var lastOld = loopEdges[^1];

                if (lastOld == firstOld)
                {
                    // Einzelne Kante bildet die gesamte Schleife (Vertex -> Vertex direkt, ein
                    // theoretischer Grenzfall): beide Enden auf den neuen Punkt umschreiben.
                    boundary.Add(newIndex, newIndex, ownerFirst);
                    continue;
                }

                boundary.Add(newIndex, firstOld.Target, ownerFirst);
                boundary.Remove(lastOld, out int ownerLast);
                boundary.Add(lastOld.Source, newIndex, ownerLast);
            }
        }

        return anyResolved;
    }

    /// <summary>
    /// Verfolgt eine einzelne, am Pinch-Vertex <paramref name="pinchVertex"/> beginnende Schleife
    /// (<paramref name="startEdge"/>) durch den Restkanten-Graphen (<paramref name="outBySource"/>,
    /// aus dem ORIGINAL-Kantensatz vor jeder Mutation aufgebaut), bis sie zu <paramref name="pinchVertex"/>
    /// zurückkehrt. Bricht sicher ab (liefert <c>false</c>), wenn der Pfad einen ANDEREN Vertex mit
    /// Grad > 2 durchläuft (dort wäre die Fortsetzung mehrdeutig) oder keine eindeutige Fortsetzung
    /// findet — der Aufrufer lässt den betroffenen Vertex dann unangetastet.
    /// </summary>
    private static bool TryTraceLoop(
        OrientedEdge startEdge,
        int pinchVertex,
        Dictionary<int, int> degree,
        Dictionary<int, List<OrientedEdge>> outBySource,
        out List<OrientedEdge> loopEdges)
    {
        loopEdges = [startEdge];
        int current = startEdge.Target;
        // Schutz gegen (hier eigentlich unerwartete) Endlosschleifen bei inkonsistenten Graphen.
        int guard = outBySource.Count + 4;
        while (current != pinchVertex)
        {
            if (guard-- <= 0)
                return false;
            if (degree.GetValueOrDefault(current) > 2)
                return false;
            if (!outBySource.TryGetValue(current, out var candidates) || candidates.Count != 1)
                return false;
            var next = candidates[0];
            loopEdges.Add(next);
            current = next.Target;
        }
        return true;
    }

    /// <summary>
    /// Gleicht kollineare Randpunkte zwischen ALLEN teilnehmenden Flächen ab (nicht nur paarweise
    /// nach Typ wie zuvor — auch Ground↔Roof, das früher übersprungen wurde), bis zu einem Fixpunkt:
    /// jede Fläche erhält Punkte nachgetragen, die eine andere Fläche als echte Ecke braucht, die
    /// diese Fläche selbst beim Heilen aber als lokal redundant (kollinear) entfernt hatte
    /// (<c>Partition.GetComponentRings</c> im DCEL-Pfad bzw. der äquivalente Reject-und-
    /// Fallback im Array-Fastpath). Vorbedingung für <see cref="TryBuildAdjacency"/>: erst danach
    /// zerfällt ein gemeinsamer physischer Rand auf beiden Seiten garantiert in dieselben
    /// Teilkanten, sodass ein exakter Vertex-Paar-Vergleich sie als zusammengehörig erkennt.
    /// </summary>
    private void SynchronizeCollinearPoints(BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        // Sicherheits-Obergrenze gegen theoretisch mögliches Nicht-Konvergieren an
        // Toleranzgrenzen (Flattern zwischen zwei knapp unterschiedlichen Rundungsentscheidungen):
        // best effort, kein hartes Abbruchkriterium — bei Erreichen wird mit dem bis dahin
        // erreichten (in der Praxis nahezu immer bereits vollständigen) Stand weitergemacht.
        int guard = participants.Count + 4;
        bool changed;
        bool anyChange = false;
        var touchedSurfaces = new BitSet();
        do
        {
            changed = false;
            foreach (int si in participants)
            {
                var contourI = SurfaceContours[si];
                foreach (int sj in participants)
                {
                    if (si == sj) continue;
                    if (contourI.AddCollinearPoints(Precision, pointSpan, SurfaceContours[sj].PointIndices))
                    {
                        changed = true;
                        touchedSurfaces.Add(si);
                    }
                }
            }
            if (changed) anyChange = true;
        } while (changed && guard-- > 0);
#if DEBUG
        if (anyChange) Diagnostics.SynchronizeCollinearPointsChanged++;
#endif
        // Design Break „Solid-weite Dreiecksstruktur" Stufe 5: AddCollinearPoints mutiert die Kontur
        // DIREKT (SplitEdge), nicht über ReplaceTopology -- GlobalMesh/SurfaceTopologies/
        // SurfaceLocalCoords2D müssen daher hier separat aufgefrischt werden. Einmal je betroffener
        // Fläche NACH dem gesamten Fixpunkt-Durchlauf (nicht pro Einzelpunkt), um redundante
        // Neutriangulierung zu vermeiden.
        foreach (int s in touchedSurfaces)
            RefreshSurfaceGlobalStructures(s, pointSpan);
    }

    /// <summary>
    /// Löst Non-Manifold-Kanten (>2 Owner) auf, die nicht auf einer echten 3-Flächen-Konfiguration
    /// beruhen, sondern rein daraus entstehen, dass <see cref="SynchronizeCollinearPoints"/> einen
    /// kollinearen Punkt auch bei einem eigentlich unbeteiligten Owner einträgt (er liegt dort
    /// zufällig, innerhalb der Punkttoleranz, ebenfalls kollinear auf dessen eigener Kante). Kriterium:
    /// Für jeden Owner wird die Ursprungskante bestimmt (<see cref="SurfaceContour.SyntheticPointOrigins"/>
    /// eines der beiden Endpunkte, sonst die Kante selbst, falls für diesen Owner nicht-synthetisch).
    /// Stimmt die Ursprungskante bei ALLEN Ownern bis auf genau einen überein, ist dieser eine Owner
    /// der überschüssige — seine Beteiligung wird per <see cref="SurfaceContour.TryRevertSyntheticPoint"/>
    /// zurückgenommen (Kante existiert danach dort nicht mehr). Andernfalls (keine eindeutige Mehrheit,
    /// z. B. echte 3-Flächen-Pinches) bleibt die Kante unangetastet — der bestehende
    /// <see cref="TryBuildAdjacencyAndOrientViaMesh"/>-Fehlerpfad greift dann unverändert, kein
    /// Korrektheitsrisiko.
    /// <para>
    /// Design Break „Vollständige Halbkantenumstellung" Schritt N4: baut ein eigenes, frühes
    /// <see cref="GlobalTriangleMesh"/> und nutzt <see cref="GlobalTriangleMesh.TryRemoveVertex"/> zur Mutation
    /// (die <see cref="SurfaceContour.SyntheticPointOrigins"/>-Pflege bleibt reine
    /// Kontur-Metadaten-Arbeit und unverändert); am Ende wird die neue Ringtopologie je betroffener
    /// Surface über <see cref="SurfaceContour.ReplaceTopology"/> zurückgeschrieben. Die
    /// Kandidatenkanten UND ihre Bearbeitungsreihenfolge kommen bewusst weiterhin aus
    /// <see cref="BuildEdgeOwnerMap"/> statt aus <see cref="GlobalTriangleMesh.NonManifoldGroups"/>:
    /// empirisch (DDn) zeigte sich, dass D2 — anders als D4 (N3) — von der Bearbeitungsreihenfolge
    /// mehrerer Non-Manifold-Gruppen abhängt (eine frühere Auflösung kann via
    /// <see cref="SurfaceContour.SyntheticPointOrigins"/> die Mehrheitsbildung einer späteren
    /// Gruppe an derselben Kontur beeinflussen) — `mesh.NonManifoldGroups`s interne
    /// Aufbaureihenfolge unterscheidet sich von der historischen `BuildEdgeOwnerMap`-Reihenfolge
    /// und hätte dadurch stillschweigend andere (wenn auch nicht falsche, nur andere) Ergebnisse
    /// geliefert. Beide Quellen liefern nachweislich (N2-Cross-Check, 95.563/95.563) dieselbe
    /// MENGE an Gruppen — nur die Reihenfolge unterscheidet sich.
    /// </para>
    /// </summary>
    private void TryResolveRedundantSyntheticEdges(BitSet participants)
    {
        if (!Topology2D.Indexed.GlobalTriangleMesh.TryBuild(this, participants, out var mesh, out _) || mesh is null)
        {
#if DEBUG
            Diagnostics.RedundantSyntheticEdgeMeshBuildFailed++;
#endif
            return;
        }

        var edgeOwners = BuildEdgeOwnerMap(participants);
        var touchedSurfaces = new BitSet();

        foreach (var ((a, b), owners) in edgeOwners)
        {
            if (owners.Count <= 2)
                continue;

            var origins = new (int A, int B)[owners.Count];
            for (int i = 0; i < owners.Count; i++)
            {
                var contour = SurfaceContours[owners[i]];
                if (!contour.SyntheticPointOrigins.TryGetValue(a, out var origin)
                    && !contour.SyntheticPointOrigins.TryGetValue(b, out origin))
                {
                    origin = (a, b);
                }
                origins[i] = origin;
            }

            // Nach Ursprungskante gruppieren: löst nur auf, wenn genau EIN Owner eine abweichende
            // Ursprungskante hat und ALLE übrigen (>= 2) untereinander übereinstimmen — sonst
            // (z. B. echte 3-Flächen-Pinches ohne gemeinsame Ursprungskante) unangetastet lassen.
            var groups = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < owners.Count; i++)
            {
                if (!groups.TryGetValue(origins[i], out var members))
                {
                    members = new List<int>(2);
                    groups[origins[i]] = members;
                }
                members.Add(i);
            }

            if (groups.Count != 2)
                continue;

            int minorityIndex = -1;
            foreach (var members in groups.Values)
            {
                if (members.Count == 1)
                {
                    minorityIndex = members[0];
                }
                else if (members.Count != owners.Count - 1)
                {
                    minorityIndex = -1;
                    break;
                }
            }

            if (minorityIndex < 0)
                continue;

            int minoritySurface = owners[minorityIndex];
            var minorityContour = SurfaceContours[minoritySurface];
            int syntheticEndpoint = minorityContour.SyntheticPointOrigins.ContainsKey(a) ? a
                : minorityContour.SyntheticPointOrigins.ContainsKey(b) ? b
                : -1;
            if (syntheticEndpoint < 0)
                continue;

            if (mesh.TryRemoveVertex(minoritySurface, syntheticEndpoint))
            {
                minorityContour.SyntheticPointOrigins.Remove(syntheticEndpoint);
                touchedSurfaces.Add(minoritySurface);
#if DEBUG
                Diagnostics.RedundantSyntheticEdgeResolved++;
#endif
            }
        }

        foreach (int s in touchedSurfaces)
        {
            if (!mesh.TryGetSurfaceRings(s, out var globalIndices, out var ringOffsets))
                continue;

            var edges = new HashSet<OrientedEdge>(globalIndices.Count);
            var points = new BitSet();
            for (int r = 0; r < ringOffsets.Count - 1; r++)
            {
                int start = ringOffsets[r];
                int end = ringOffsets[r + 1];
                for (int i = start; i < end; i++)
                {
                    int src = globalIndices[i];
                    int tgt = globalIndices[i + 1 == end ? start : i + 1];
                    edges.Add(new OrientedEdge(src, tgt));
                    points.Add(src);
                }
            }
            SurfaceContours[s].ReplaceTopology(points, edges);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 5: siehe Kommentar an der T3-Stelle.
            RefreshSurfaceGlobalStructures(s, CollectionsMarshal.AsSpan(Points));
        }
    }

    /// <summary>
    /// Kollabiert kurze Non-Manifold-Kanten (>2 Owner, KEIN koplanares Owner-Paar — echter
    /// Kante-Pinch, nicht die Zuständigkeit von <see cref="TryResolveRedundantSyntheticEdges"/> —
    /// mit Länge unter <see cref="Precision.PinchEdgeThreshold"/>) auf einen einzigen, kanonischen
    /// Endpunkt. Typischer Fall: dieselbe physische Gebäudeecke wurde in den Quelldaten zweimal mit
    /// wenigen Zentimetern Abstand digitalisiert, wodurch zwei rechtwinklige Wände und eine
    /// Dach-/Bodenfläche sich eine winzige Kante statt eines gemeinsamen Punktes teilen — keine echte
    /// First-/Grat-Situation (die bleibt, > <see cref="Precision.PinchEdgeThreshold"/>, unangetastet
    /// und fällt weiterhin dem bestehenden <see cref="TryBuildAdjacencyAndOrientViaMesh"/>-Fehlerpfad
    /// zu). Nach dem Kollaps hat der kanonische Punkt alle beteiligten Flächen als Nachbarn — ein
    /// gewöhnlicher Mehrflächen-Eckpunkt, den <see cref="TryRecalculateVertex"/> bereits korrekt
    /// verarbeitet. Sicherheitsnetz: erst bei ALLEN Ownern prüfen, ob
    /// <see cref="GlobalTriangleMesh.CanRemoveVertex"/> dort strukturell möglich ist (Grad-2-
    /// Vorbedingung), bevor irgendeine Mutation committet wird — scheitert es für auch nur einen
    /// Owner, bleibt die Kante komplett unangetastet.
    /// <para>
    /// Design Break „Vollständige Halbkantenumstellung" Schritt N3: baut ein eigenes, frühes
    /// <see cref="GlobalTriangleMesh"/> (statt <see cref="BuildEdgeOwnerMap"/> auf
    /// <c>SurfaceContours[s].Edges</c>), nutzt dessen <see cref="GlobalTriangleMesh.NonManifoldGroups"/>
    /// zur Kandidatensuche und die N1-Mutationsprimitive (<see cref="GlobalTriangleMesh.CanRemoveVertex"/>/
    /// <see cref="GlobalTriangleMesh.TryRemoveVertex"/>) zur Mutation; am Ende wird die neue Ringtopologie
    /// je betroffener Surface über <see cref="SurfaceContour.ReplaceTopology"/> zurückgeschrieben.
    /// Scheitert der Mesh-Aufbau (Sicherheitsnetz — an dieser Pipeline-Stelle, vor D6, theoretisch
    /// nicht für jede Kontur garantiert), bleibt diese Methode für den Durchlauf ein No-Op, exakt
    /// wie heute, wenn sie schlicht keine passende Kante findet.
    /// </para>
    /// </summary>
    private void TryCollapseShortPinchEdges(BitSet participants)
    {
        if (!Topology2D.Indexed.GlobalTriangleMesh.TryBuild(this, participants, out var mesh, out _) || mesh is null)
        {
#if DEBUG
            Diagnostics.ShortPinchMeshBuildFailed++;
#endif
            return;
        }

        var pointSpan = CollectionsMarshal.AsSpan(Points);
        var touchedSurfaces = new BitSet();

        foreach (var group in mesh.NonManifoldGroups)
        {
            int a = group.VertexA;
            int b = group.VertexB;
            var owners = group.OwnerSurfaces;

            bool coplanarPairFound = false;
            for (int i = 0; i < owners.Count && !coplanarPairFound; i++)
            {
                var planeA = SurfacePlanes[owners[i]];
                for (int j = i + 1; j < owners.Count; j++)
                {
                    if (planeA.DiHedralAngleCosTo(SurfacePlanes[owners[j]]) >= 0.7071)
                    {
                        coplanarPairFound = true;
                        break;
                    }
                }
            }
            if (coplanarPairFound)
                continue;

            var d = pointSpan[b] - pointSpan[a];
            double lengthSquared = d.GetElement(0) * d.GetElement(0) + d.GetElement(1) * d.GetElement(1) + d.GetElement(2) * d.GetElement(2);
            if (lengthSquared >= Precision.PinchEdgeThreshold * Precision.PinchEdgeThreshold)
                continue;

            // a < b (Schlüssel-Normalisierung in AssignTwinsAndVertexRefs) — a als kanonischen
            // Punkt behalten, b entfernen. Erst bei ALLEN Ownern die Machbarkeit prüfen, bevor
            // irgendeine Mutation committet wird.
            bool allRemovable = true;
            foreach (int s in owners)
            {
                if (!mesh.CanRemoveVertex(s, b))
                {
                    allRemovable = false;
                    break;
                }
            }
            if (!allRemovable)
                continue;

            foreach (int s in owners)
            {
                mesh.TryRemoveVertex(s, b);
                touchedSurfaces.Add(s);
            }
#if DEBUG
            Diagnostics.ShortPinchEdgeCollapsed++;
#endif
        }

        foreach (int s in touchedSurfaces)
        {
            if (!mesh.TryGetSurfaceRings(s, out var globalIndices, out var ringOffsets))
                continue;

            var edges = new HashSet<OrientedEdge>(globalIndices.Count);
            var points = new BitSet();
            for (int r = 0; r < ringOffsets.Count - 1; r++)
            {
                int start = ringOffsets[r];
                int end = ringOffsets[r + 1];
                for (int i = start; i < end; i++)
                {
                    int src = globalIndices[i];
                    int tgt = globalIndices[i + 1 == end ? start : i + 1];
                    edges.Add(new OrientedEdge(src, tgt));
                    points.Add(src);
                }
            }
            SurfaceContours[s].ReplaceTopology(points, edges);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 5: siehe Kommentar an der T3-Stelle.
            RefreshSurfaceGlobalStructures(s, CollectionsMarshal.AsSpan(Points));
        }
    }

    /// <summary>
    /// Löst lange Non-Manifold-Kanten (>2 Owner, kein koplanares Paar, Länge ≥
    /// <see cref="Precision.PinchEdgeThreshold"/> — die von <see cref="TryCollapseShortPinchEdges"/>
    /// nicht erfasste Restklasse) per echtem Ebenenschnitt auf: First/Grat zweier Dachflächen trifft
    /// eine Wand-Traufe scheinbar über den ganzen Kanten-Lauf, tatsächlich aber nur in einem Punkt —
    /// dem 3-Ebenen-Schnittpunkt von Wand + beiden Dachflächen (<see cref="IPlane.IntersectThreePlanes"/>,
    /// dieselbe Mathematik wie <see cref="TryRecalculateVertex"/> für gewöhnliche Mehrflächen-Vertices,
    /// hier nur vorgelagert angewendet, um die Kante an der richtigen Stelle zu teilen). Beschränkt
    /// sich bewusst auf die Kombination „eine Vertikalebene (Wand) + zwei generische/Dachebenen":
    /// bei drei Vertikalebenen (mehrere Gebäudeflügel treffen an einer vertikalen Ecke zusammen) hat
    /// <see cref="IPlane.IntersectThreePlanes"/> keinen eindeutigen Schnittpunkt (Rückgabe <c>false</c>)
    /// — dieser Fall bleibt bewusst unangetastet, braucht eine echte Volumenteilung statt eines
    /// Ebenenschnitts. Sicherheitsnetz durchgehend: jede Plausibilitätsprüfung kann sauber abbrechen,
    /// dann bleibt die Kante unverändert und der bestehende
    /// <see cref="TryBuildAdjacencyAndOrientViaMesh"/>-Fehlerpfad greift wie bisher.
    /// <para>
    /// Design Break „Vollständige Halbkantenumstellung" Schritt N5: baut ein eigenes, frühes
    /// <see cref="GlobalTriangleMesh"/> und mutiert über <see cref="GlobalTriangleMesh.TrySplitEdgeAt"/>/
    /// <see cref="GlobalTriangleMesh.TryRenameVertex"/> statt direkt auf
    /// <c>SurfaceContours[s].Edges</c>; am Ende wird die neue Ringtopologie je betroffener Surface
    /// über <see cref="SurfaceContour.ReplaceTopology"/> zurückgeschrieben. Kandidatenerkennung UND
    /// Bearbeitungsreihenfolge bleiben bewusst bei <see cref="BuildEdgeOwnerMap"/> statt
    /// <see cref="GlobalTriangleMesh.NonManifoldGroups"/> — Schritt N4 (D2) zeigte, dass diese Codebasis
    /// order-sensitive Sicherheitsnetze enthalten kann; ohne konkreten Bedarf wird deshalb die
    /// historisch bewährte Reihenfolge beibehalten, nur das Mutations-Backend wechselt.
    /// </para>
    /// </summary>
    private void TryResolveLongPinchEdges(BitSet participants)
    {
        if (!Topology2D.Indexed.GlobalTriangleMesh.TryBuild(this, participants, out var mesh, out _) || mesh is null)
        {
#if DEBUG
            Diagnostics.LongPinchMeshBuildFailed++;
#endif
            return;
        }

        var edgeOwners = BuildEdgeOwnerMap(participants);
        var touchedSurfaces = new BitSet();

        foreach (var ((a, b), owners) in edgeOwners)
        {
            if (owners.Count != 3)
                continue;

            // Neu erfassen statt vor der Schleife: ein vorheriger Schleifendurchlauf kann per
            // Points.Add(...) das Backing-Array reallozieren, ein vorher erfasster Span wäre dann
            // veraltet (führte zu IndexOutOfRangeException bei mehreren langen Pinches im selben Part).
            var pointSpan = CollectionsMarshal.AsSpan(Points);

            bool coplanarPairFound = false;
            for (int i = 0; i < 3 && !coplanarPairFound; i++)
            {
                for (int j = i + 1; j < 3; j++)
                {
                    if (SurfacePlanes[owners[i]].DiHedralAngleCosTo(SurfacePlanes[owners[j]]) >= 0.7071)
                    {
                        coplanarPairFound = true;
                        break;
                    }
                }
            }
            if (coplanarPairFound)
                continue;

            var pa = pointSpan[a];
            var pb = pointSpan[b];
            var dir = pb - pa;
            double lenSq = dir.GetElement(0) * dir.GetElement(0) + dir.GetElement(1) * dir.GetElement(1) + dir.GetElement(2) * dir.GetElement(2);
            if (lenSq < Precision.PinchEdgeThreshold * Precision.PinchEdgeThreshold)
                continue; // TryCollapseShortPinchEdges ist für die kurze Klasse zuständig.

            // Genau eine Vertikalebene (Wand) als "durchlaufenden" Owner identifizieren; die übrigen
            // zwei Kombinationen (0 oder ≥2 Vertikalebenen) sind entweder kein bekanntes Muster oder
            // die singuläre Mehr-Wand-Ecke (Muster A) — bewusst unangetastet lassen.
            int throughPos = -1;
            int verticalCount = 0;
            for (int i = 0; i < 3; i++)
            {
                if (SurfacePlanes[owners[i]] is VerticalPlane)
                {
                    verticalCount++;
                    throughPos = i;
                }
            }
            if (verticalCount != 1)
                continue;

            int wallOwner = owners[throughPos];
            int roofA = owners[(throughPos + 1) % 3];
            int roofB = owners[(throughPos + 2) % 3];

            var mid = (pa + pb) * Vector256.Create(0.5, 0.5, 0.5, 0.5);
            if (!IPlane.IntersectThreePlanes(SurfacePlanes[wallOwner], SurfacePlanes[roofA], SurfacePlanes[roofB],
                    mid, out var p, out _))
                continue; // Singulär (Muster A) oder sonst nicht auflösbar.

            // Plausibilität: P muss nahe der Geraden a-b liegen und darf nicht weit über das Segment
            // hinausragen (großzügige Marge, da reale Digitalisierung leicht über die Endpunkte
            // hinausragen kann).
            var ap = p - pa;
            double t = (ap.GetElement(0) * dir.GetElement(0) + ap.GetElement(1) * dir.GetElement(1) + ap.GetElement(2) * dir.GetElement(2)) / lenSq;
            if (t < -0.5 || t > 1.5)
                continue;
            var onLine = pa + dir * Vector256.Create(t, t, t, t);
            var perp = p - onLine;
            double perpDistSq = perp.GetElement(0) * perp.GetElement(0) + perp.GetElement(1) * perp.GetElement(1) + perp.GetElement(2) * perp.GetElement(2);
            if (perpDistSq > 9 * Precision.PointThresholdSquared)
                continue;

            // roofA/roofB nach a-Seite/b-Seite zuordnen: Durchschnittsposition ihrer ÜBRIGEN Punkte
            // (außer a,b) entlang der a→b-Richtung projizieren — die Fläche, deren übrige Punkte im
            // Mittel näher an a liegen, ist a-seitig.
            if (!TryGetAverageProjection(roofA, a, b, pa, dir, lenSq, pointSpan, out double avgTA))
                continue;
            if (!TryGetAverageProjection(roofB, a, b, pa, dir, lenSq, pointSpan, out double avgTB))
                continue;
            if (Math.Abs(avgTA - avgTB) < 0.05)
                continue; // Zuordnung nicht eindeutig genug.

            int aSideOwner = avgTA < avgTB ? roofA : roofB;
            int bSideOwner = avgTA < avgTB ? roofB : roofA;

            int newIndex = Points.Count;
            Points.Add(p);
            PointSurfaces.Add(new BitSet());

            mesh.TrySplitEdgeAt(wallOwner, a, b, newIndex);
            mesh.TryRenameVertex(aSideOwner, b, newIndex);
            mesh.TryRenameVertex(bSideOwner, a, newIndex);
            touchedSurfaces.Add(wallOwner);
            touchedSurfaces.Add(aSideOwner);
            touchedSurfaces.Add(bSideOwner);
#if DEBUG
            Diagnostics.LongPinchResolved++;
#endif
        }

        foreach (int s in touchedSurfaces)
        {
            if (!mesh.TryGetSurfaceRings(s, out var globalIndices, out var ringOffsets))
                continue;

            var edges = new HashSet<OrientedEdge>(globalIndices.Count);
            var points = new BitSet();
            for (int r = 0; r < ringOffsets.Count - 1; r++)
            {
                int start = ringOffsets[r];
                int end = ringOffsets[r + 1];
                for (int i = start; i < end; i++)
                {
                    int src = globalIndices[i];
                    int tgt = globalIndices[i + 1 == end ? start : i + 1];
                    edges.Add(new OrientedEdge(src, tgt));
                    points.Add(src);
                }
            }
            SurfaceContours[s].ReplaceTopology(points, edges);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 5: siehe Kommentar an der T3-Stelle.
            RefreshSurfaceGlobalStructures(s, CollectionsMarshal.AsSpan(Points));
        }
    }

    /// <summary>
    /// Projiziert alle Punkte der Kontur <paramref name="surfaceIndex"/> außer <paramref name="a"/>/
    /// <paramref name="b"/> selbst auf die Gerade durch <paramref name="a"/> in Richtung
    /// <paramref name="dir"/> (Parameter <c>t</c>, 0 = <paramref name="a"/>, 1 = <paramref name="b"/>)
    /// und liefert den Mittelwert. Für <see cref="TryResolveLongPinchEdges"/>: bestimmt, ob eine
    /// Dachfläche eher a-seitig (kleineres t) oder b-seitig (größeres t) liegt. Liefert <c>false</c>,
    /// wenn die Kontur außer <paramref name="a"/>/<paramref name="b"/> keine weiteren Punkte hat.
    /// </summary>
    private bool TryGetAverageProjection(
        int surfaceIndex, int a, int b,
        Vector256<double> origin, Vector256<double> dir, double lenSq,
        ReadOnlySpan<Vector256<double>> pointSpan,
        out double averageT)
    {
        double sum = 0;
        int count = 0;
        foreach (int pi in SurfaceContours[surfaceIndex].PointIndices)
        {
            if (pi == a || pi == b)
                continue;
            var v = pointSpan[pi] - origin;
            double t = (v.GetElement(0) * dir.GetElement(0) + v.GetElement(1) * dir.GetElement(1) + v.GetElement(2) * dir.GetElement(2)) / lenSq;
            sum += t;
            count++;
        }
        if (count == 0)
        {
            averageT = 0;
            return false;
        }
        averageT = sum / count;
        return true;
    }

    /// <summary>
    /// Design Break M4: baut die Halbkantenstruktur aus den (bereits kollinear-synchronisierten und
    /// D2/D4/D6-bereinigten) Konturen der teilnehmenden Flächen auf (<see cref="GlobalTriangleMesh.TryBuild"/>)
    /// und legt bei Erfolg deren Orientierung konsistent fest
    /// (<see cref="GlobalTriangleMesh.TryPropagateOrientation"/>) — ersetzt die frühere dictionary-basierte
    /// <c>TryBuildAdjacency</c>+<c>TryPropagateOrientation</c>-Kombination vollständig (identische
    /// Datenquelle: <c>SurfaceContours[s].Edges</c>). Non-Manifold-Kanten (≥3 Owner, oder der noch
    /// seltenere Fall einer nicht sauber geschlossenen Kontur) führen — wie zuvor — zu einem
    /// SOFORTIGEN Fehlschlag ohne Orientierungsversuch (<paramref name="isNonManifold"/>=true);
    /// andernfalls entscheidet die BFS-Paritätspropagation. <paramref name="conflictA"/>/
    /// <paramref name="conflictB"/> haben (wie zuvor) keine beobachtbare Auswirkung auf das
    /// Endergebnis — ein Fehlschlag hier lässt die gesamte Heilung scheitern, bevor
    /// <see cref="SurfaceErrors"/> je die Ausgabe erreicht; sie dienen nur der Konsistenz mit dem
    /// bestehenden Diagnose-/Fehlerpfad-Stil.
    /// </summary>
    private bool TryBuildAdjacencyAndOrientViaMesh(
        BitSet participants, BitSet grounds,
        out int conflictA, out int conflictB, out bool isNonManifold,
        out Topology2D.Indexed.GlobalTriangleMesh? mesh, out bool[] flipOf)
    {
        conflictA = -1;
        conflictB = -1;
        isNonManifold = false;
        flipOf = [];

        if (!Topology2D.Indexed.GlobalTriangleMesh.TryBuild(this, participants, out mesh, out var stats) || mesh is null)
        {
            isNonManifold = true;
            TryFindNonManifoldPair(participants, out conflictA, out conflictB);
            mesh = null;
            return false;
        }
#if DEBUG
        Topology2D.Indexed.GlobalTriangleMesh.Diagnostics.Accumulate(stats);
        CrossCheckNonManifoldGroups(mesh, participants);
#endif

        if (stats.NonManifoldEdges > 0)
        {
            isNonManifold = true;
            TryFindNonManifoldPair(participants, out conflictA, out conflictB);
            mesh = null;
            return false;
        }

        if (!mesh.TryPropagateOrientation(participants, grounds, out flipOf, out conflictA, out conflictB))
        {
            mesh = null;
            return false;
        }

        foreach (int s in participants)
        {
            if (!flipOf[s]) continue;
            SurfaceContours[s] = SurfaceContours[s].InvertedOrientation();
            SurfacePlanes[s] = SurfacePlanes[s].Flipped();
        }

        return true;
    }

    /// <summary>
    /// Findet ein konkretes Owner-Paar einer echten Non-Manifold-Kante (≥3 Owner) für die
    /// <see cref="SurfaceErrors"/>-Markierung — nutzt <see cref="BuildEdgeOwnerMap"/> wie
    /// <see cref="ClassifyNonManifoldEdges"/>/D2/D4/D6. Nur für die Fehlerdiagnose (ohne
    /// beobachtbare Auswirkung auf das Endergebnis, siehe <see cref="TryBuildAdjacencyAndOrientViaMesh"/>).
    /// </summary>
    private void TryFindNonManifoldPair(BitSet participants, out int conflictA, out int conflictB)
    {
        var edgeOwners = BuildEdgeOwnerMap(participants);

        foreach (var owners in edgeOwners.Values)
        {
            if (owners.Count >= 3)
            {
                conflictA = owners[0];
                conflictB = owners[1];
                return;
            }
        }

        // Fallback (sollte praktisch nie erreicht werden, wenn stats.NonManifoldEdges > 0 war,
        // bzw. bei einer nicht geschlossenen Kontur ohne echten >=3-Owner-Fund).
        participants.TryGetFirst(out conflictA);
        conflictB = conflictA;
    }

    /// <summary>
    /// Löst einen von <see cref="TryPropagateOrientation"/> gemeldeten Konflikt zwischen zwei direkt
    /// benachbarten Flächen (D7): dieselbe Ursache wie <see cref="TryResolveRedundantSyntheticEdges"/>
    /// (D2) — <see cref="SynchronizeCollinearPoints"/> hat einen Punkt fälschlich in eine der beiden
    /// Konturen propagiert —, hier aber bleibt die geteilte Kante ein unauffälliges 2-Owner-Paar mit
    /// falscher statt fehlender Zuordnung, für <see cref="TryBuildAdjacency"/> unsichtbar. Findet die
    /// konkrete, zwischen <paramref name="conflictA"/> und <paramref name="conflictB"/> geteilte Kante
    /// und nimmt jeden synthetischen Endpunkt (<see cref="SurfaceContour.SyntheticPointOrigins"/>) in
    /// beiden Konturen über <see cref="SurfaceContour.TryRevertSyntheticPoint"/> zurück (bereits
    /// produktiv genutzte D2-Operation, hier nur durch ein anderes Signal ausgelöst). Liefert
    /// <c>true</c>, wenn mindestens ein Revert gelang (Signal für den Aufrufer, Adjazenz und
    /// Orientierung neu zu versuchen); <c>false</c>, wenn kein Endpunkt synthetisch war oder kein
    /// Revert gelang — der bestehende <c>PropagationConflict</c>-Fehlerpfad greift dann unverändert.
    /// </summary>
    private bool TryResolvePropagationConflict(int conflictA, int conflictB)
    {
        var contourA = SurfaceContours[conflictA];
        var contourB = SurfaceContours[conflictB];

        OrientedEdge? sharedEdge = null;
        foreach (var edge in contourA.Edges)
        {
            if (contourB.Edges.Contains(edge) || contourB.Edges.Contains(edge.Flipped))
            {
                sharedEdge = edge;
                break;
            }
        }
        if (sharedEdge is null)
            return false;

        int a = sharedEdge.Value.Source;
        int b = sharedEdge.Value.Target;

        bool resolved = false;
        if (contourA.SyntheticPointOrigins.ContainsKey(a) && contourA.TryRevertSyntheticPoint(a))
            resolved = true;
        if (contourA.SyntheticPointOrigins.ContainsKey(b) && contourA.TryRevertSyntheticPoint(b))
            resolved = true;
        if (contourB.SyntheticPointOrigins.ContainsKey(a) && contourB.TryRevertSyntheticPoint(a))
            resolved = true;
        if (contourB.SyntheticPointOrigins.ContainsKey(b) && contourB.TryRevertSyntheticPoint(b))
            resolved = true;

        return resolved;
    }

    #endregion
}

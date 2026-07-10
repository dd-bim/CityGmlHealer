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
    /// ein gemeinsamer physischer Rand auf beiden Seiten in dieselben Teilkanten zerfällt; (2) einen
    /// Adjazenzgraphen zwischen Flächen aus deren gemeinsamen Kanten aufbauen
    /// (<see cref="TryBuildAdjacency"/>); (3) die Orientierung per BFS-Paritätspropagation über
    /// diesen Graphen konsistent festlegen (<see cref="TryPropagateOrientation"/>) — ersetzt einen
    /// früheren gierigen, sequenziellen Walk, dessen Ergebnis von der (nicht garantierten)
    /// Aufzählungsreihenfolge eines <c>HashSet&lt;OrientedEdge&gt;</c> abhing; (4) aus dem finalen,
    /// konsistent orientierten Zustand einmalig die offene Randkantenmenge aufbauen. Übrig
    /// bleibende, nicht gematchte Randkanten werden über <see cref="RingFinder.TryExtractSafeRings"/>
    /// zu Ringen zusammengesetzt und entweder bestehenden Surfaces zugeordnet oder als neue
    /// Roof-Surfaces (echte Löcher) angelegt. Befüllt außerdem <see cref="PointSurfaces"/>
    /// (welche Surfaces an welchem Vertex zusammentreffen), die Grundlage für
    /// <see cref="RecalculatePoints"/>.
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

#if DEBUG
        // Fundament-Schritt Halbkantenstruktur (siehe Plan "Halbkantenstruktur (Fundament) für
        // BuildingPartSolid"): rein additiv/beobachtend, beeinflusst adjacency/Rückgabewert nicht.
        if (HalfEdgeMesh.TryBuild(this, participants, out var heMesh, out var heStats))
        {
            HalfEdgeMesh.Diagnostics.Accumulate(heStats);
            if (heMesh != null)
            {
                grounds.TryGetFirst(out int heRoot);
                if (!heMesh.TryValidateOrientationParity(participants, heRoot, out _, out _))
                {
                    HalfEdgeMesh.Diagnostics.ParityConflicts++;
                }
            }
        }
#endif
        // D7: PropagationConflict ist derselbe Fehler wie D2 (überschüssige Kollinearpunkt-
        // Propagation), nur eine Stufe später sichtbar — hier bleibt die Kante ein unauffälliges
        // 2-Owner-Paar (falsche statt fehlender Zuordnung), von TryBuildAdjacency nicht erkennbar.
        // Fixpunkt-Retry: bei einem PropagationConflict den synthetischen Endpunkt der konkret
        // geteilten Kante zurücknehmen (TryResolvePropagationConflict) und die Adjazenz komplett
        // neu aufbauen, bis entweder Erfolg eintritt oder kein synthetischer Endpunkt mehr gefunden
        // wird (Sicherheitsnetz — dann greift der bisherige Fehlerpfad unverändert).
        int propagationGuard = participants.Count + 4;
        Dictionary<int, List<(int Neighbor, bool Flip)>> adjacency;
        int conflictA, conflictB;
        while (true)
        {
            if (!TryBuildAdjacency(participants, out adjacency, out conflictA, out conflictB))
            {
#if DEBUG
                Diagnostics.AdjacencyConflict++;
                ClassifyNonManifoldEdges(participants);
#endif
                SurfaceErrors[conflictA] |= SurfaceError.InvalidTopology;
                SurfaceErrors[conflictB] |= SurfaceError.InvalidTopology;
                return false;
            }

            if (TryPropagateOrientation(participants, grounds, adjacency, out conflictA, out conflictB))
                break;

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

        // Offene Randkantenmenge einmalig aus dem finalen, konsistent orientierten Zustand
        // aufbauen (ersetzt die frühere inkrementelle Pflege während des Walks): pro Kante prüfen,
        // ob ihre gespiegelte Gegenrichtung bei einer anderen Fläche schon registriert ist —
        // falls ja, ist es eine gematchte Innenkante (beide Endpunkte gehören beiden Flächen),
        // sonst eine (vorläufig) offene Randkante. Reihenfolge-unabhängig: für jedes Kantenpaar ist
        // das Ergebnis dasselbe, unabhängig davon, welche der beiden zuerst verarbeitet wird.
        var edges = new Dictionary<OrientedEdge, int>();
        var usedVertices = new BitSet[VertexCount];
        for (int i = 0; i < usedVertices.Length; i++)
        {
            usedVertices[i] = new BitSet();
        }

        foreach (int s in participants)
        {
            foreach (var edge in SurfaceContours[s].Edges)
            {
                var flipped = edge.Flipped;
                if (edges.Remove(flipped, out int otherSurface))
                {
                    usedVertices[edge.Source].Add(otherSurface);
                    usedVertices[edge.Source].Add(s);
                    usedVertices[edge.Target].Add(otherSurface);
                    usedVertices[edge.Target].Add(s);
                    continue;
                }
                edges[edge] = s;
            }
        }

        PointSurfaces.AddRange(usedVertices);

        if (edges.Count == 0)
        {
            // All edges are connected, so the mesh is closed
            return true;
        }

        // Vertex-Pinches (Grad > 2: mehrere sonst getrennte Randschleifen berühren sich im selben
        // Punkt, z. B. eine Dachgaube, die nur an ihren Eckpunkten die Hauptdachfläche berührt)
        // auflösen, BEVOR RingFinder sie mangels eindeutiger Fortsetzung unangetastet lässt. Rein
        // additiv/opportunistisch: bleibt danach dennoch ein Grad->2-Knoten übrig, greift unten
        // exakt der bisherige Fehlerpfad.
        TrySeparatePinchLoops(edges);
        // TrySeparatePinchLoops kann Points.Add(...) auslösen (Pinch-Vertex-Duplizierung); die davor
        // erfasste pointSpan kann dadurch auf ein reallozierte, veraltetes Backing-Array zeigen —
        // vor jeder weiteren Verwendung neu erfassen.
        pointSpan = CollectionsMarshal.AsSpan(Points);

        // Schließe Ringe
        if (!RingFinder.TryExtractSafeRings(edges, out var rings))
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

            int src = ring[^1].Vertex;
            var contourEdges = SurfaceContours[minSurfaceIndex].Edges;
            var contourPoints = SurfaceContours[minSurfaceIndex].PointIndices;
            var newPoints = new BitSet();
            foreach (var (tgt, surfaceIndex) in ring)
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

            var area = VectorExtensions.CalculatePolygonArea(CollectionsMarshal.AsSpan(orderedPoints), plane.Normal);
            var newSurfaceId = NewSurfaceId();
            SurfaceGmlIds.Add(newSurfaceId);
            SurfaceTypes.Add(SurfaceType.Roof);
            SurfaceAttributes.Add([]);
            SurfaceErrors.Add(SurfaceError.None);
            SurfaceCorrections.Add(SurfaceCorrection.NewSurface);
            SurfaceTriangleIndices.Add([]); // Wird später gefüllt, wenn die Dreiecksvermaschung stattfindet
            SurfacePlanes.Add(plane!);
            var contour = new SurfaceContour(contourPoints, contourEdges, area);
            SurfaceContours.Add(contour);
        }

#if DEBUG
        if (edges.Count != 0)
        {
            Diagnostics.LeftoverEdgesAtEnd++;
            ClassifyNonManifoldVertices(edges);
        }
        else
            Diagnostics.SuccessViaRings++;
#endif
        return edges.Count == 0;
    }

#if DEBUG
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
        public static int NonManifoldConflicts;
        public static int PairFlipConflicts;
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

        public static void PrintSummary()
        {
            Console.WriteLine("=== FindHolesAndOrientSurfaces Diagnostics ===");
            Console.WriteLine($"  PreCheck (grounds/walls/roofs Mindestanzahl): {PreCheck}");
            Console.WriteLine($"  Adjacency-Konflikt (davon Non-Manifold={NonManifoldConflicts}, PairFlip={PairFlipConflicts}): {AdjacencyConflict}");
            Console.WriteLine($"  Propagation-Konflikt (BFS-Rückkante inkonsistent): {PropagationConflict}");
            Console.WriteLine($"  Propagation-Konflikt per Synthetic-Point-Revert aufgelöst (D7): {PropagationConflictResolved}");
            Console.WriteLine($"  SynchronizeCollinearPoints hat mind. 1x etwas geändert (Parts): {SynchronizeCollinearPointsChanged}");
            Console.WriteLine($"  Redundante Synthetic-Edge per D2 aufgelöst (Kanten): {RedundantSyntheticEdgeResolved}");
            Console.WriteLine($"  RingFinder fehlgeschlagen: {RingFinderFail}");
            Console.WriteLine($"  Plane-Erstellung für neue Dachfläche fehlgeschlagen: {PlaneFail}");
            Console.WriteLine($"  Übrig gebliebene Kanten am Ende (nicht alle Ringe zugeordnet): {LeftoverEdgesAtEnd}");
            Console.WriteLine($"  Erfolgreich über Ring-Verarbeitung: {SuccessViaRings}");
            Console.WriteLine($"  Non-Manifold-Klassifikation: Kante-Merge-Kandidat={NonManifoldEdgeMergeCandidate}, Kante-Pinch={NonManifoldEdgePinch}, Vertex-Pinch={NonManifoldVertexPinch}");
            Console.WriteLine($"  Kante-Pinch Längenverteilung: <5cm={EdgePinchLenBucket0}, 5-10cm={EdgePinchLenBucket1}, 10-20cm={EdgePinchLenBucket2}, 20-50cm={EdgePinchLenBucket3}, 50cm-1m={EdgePinchLenBucket4}, >1m={EdgePinchLenBucket5}");
            Console.WriteLine($"  Vertex-Pinch-Auflösung (D3): aufgelöst={VertexPinchResolved}, nicht eindeutig auflösbar={VertexPinchUnresolved}");
            Console.WriteLine($"  Lange Kanten-Pinches per Ebenenschnitt aufgelöst (D6): {LongPinchResolved}");
        }
    }

    /// <summary>
    /// Klassifiziert, bei einer Kante mit mehr als zwei Ownern (echter Non-Manifold-Fund, von
    /// <see cref="TryBuildAdjacency"/> nur bis zum dritten Owner verfolgt), ob unter den Ownern ein
    /// koplanares Paar existiert (Diederwinkel-Cosinus ≥ 0.7071, dieselbe Schwelle wie
    /// <see cref="MergeSurfaces"/>) — dann wäre die Kante durch Verschmelzen der beiden Flächen
    /// interior zu machen (Merge-Kandidat) — oder ob alle Owner-Paare echt verschieden orientiert
    /// sind (echter Pinch, nur durch Splitten in mehrere Solids auflösbar). Rein additive
    /// Diagnose-Zählung, baut die Owner-Multimap unabhängig von <see cref="TryBuildAdjacency"/> neu
    /// auf, um (anders als dort) alle Owner pro Kante zu sehen, nicht nur die ersten zwei.
    /// </summary>
    private void ClassifyNonManifoldEdges(BitSet participants)
    {
        var edgeOwners = new Dictionary<(int, int), List<int>>();
        foreach (int s in participants)
        {
            foreach (var edge in SurfaceContours[s].Edges)
            {
                bool dir = edge.Source < edge.Target;
                var key = dir ? (edge.Source, edge.Target) : (edge.Target, edge.Source);
                if (!edgeOwners.TryGetValue(key, out var owners))
                {
                    owners = new List<int>(2);
                    edgeOwners[key] = owners;
                }
                if (!owners.Contains(s))
                    owners.Add(s);
            }
        }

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
    /// extrahierte Randkanten (<paramref name="leftoverEdges"/>): ein Vertex, an dem mehr als zwei
    /// dieser Kanten enden bzw. beginnen, ist ein Berührpunkt zweier sonst getrennter Randschleifen
    /// (Vertex-Pinch) — <see cref="RingFinder"/> lehnt das korrekt ab, statt eine der beiden
    /// Schleifen zu erraten. Rein additive Diagnose-Zählung, kein Zustand wird verändert.
    /// </summary>
    private void ClassifyNonManifoldVertices(Dictionary<OrientedEdge, int> leftoverEdges)
    {
        var incidence = new Dictionary<int, int>();
        foreach (var edge in leftoverEdges.Keys)
        {
            incidence.TryGetValue(edge.Source, out int sourceCount);
            incidence[edge.Source] = sourceCount + 1;
            incidence.TryGetValue(edge.Target, out int targetCount);
            incidence[edge.Target] = targetCount + 1;
        }

        foreach (int count in incidence.Values)
        {
            if (count > 2)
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
    private void TrySeparatePinchLoops(Dictionary<OrientedEdge, int> edges)
    {
        int guard = edges.Count + 4;
        while (TrySeparatePinchLoopsPass(edges) && guard-- > 0)
        {
            // Nächster Durchlauf: TrySeparatePinchLoopsPass baut degree/outBySource aus dem jetzt
            // bereits mutierten edges-Stand neu auf — vormals blockierte Vertices (deren
            // blockierender Nachbar inzwischen aufgelöst wurde) können jetzt gelingen.
        }
    }

    /// <summary>
    /// Ein einzelner Durchlauf: löst Vertex-Pinches in den übrig gebliebenen Randkanten
    /// <paramref name="edges"/> auf, bevor <see cref="RingFinder.TryExtractSafeRings"/> aufgerufen
    /// wird: an einem Vertex mit Grad > 2 berühren sich mehrere sonst getrennte Randschleifen im
    /// selben 3D-Punkt (z. B. eine Dachgaube, die nur an ihren Eckpunkten die Hauptdachfläche
    /// berührt) — <see cref="RingFinder"/> lehnt das dort korrekt ab, statt eine der Schleifen zu
    /// erraten. Für jede so beteiligte Schleife außer einer wird der Pinch-Vertex auf einen neuen,
    /// koordinatengleichen Punkt dupliziert (reine Index-Duplizierung, keine neue Geometrie); danach
    /// hat der ursprüngliche Vertex überall Grad ≤ 2, und die nachfolgende, unveränderte
    /// Ring-zu-Fläche-Zuordnung (inkl. Loch-Bildung in der Trägerfläche, siehe unten) kann jede
    /// Schleife eigenständig verarbeiten. Rein additiv/opportunistisch: kann eine Schleife nicht
    /// eindeutig verfolgt werden (z. B. weil sie durch einen weiteren, noch unbehandelten
    /// Pinch-Vertex läuft), bleibt der betroffene Vertex in DIESEM Durchlauf unangetastet — ein
    /// Folgedurchlauf (<see cref="TrySeparatePinchLoops"/>) kann ihn lösen, sobald der blockierende
    /// Nachbar aufgelöst ist; bleibt er auch dann blockiert, greift der bisherige Fehlerpfad
    /// (<c>LeftoverEdgesAtEnd</c>) unverändert, kein Korrektheitsrisiko gegenüber dem Verhalten vor
    /// diesem Schritt. Liefert <c>true</c>, wenn in diesem Durchlauf mindestens ein Vertex aufgelöst
    /// wurde (Signal für <see cref="TrySeparatePinchLoops"/>, einen weiteren Durchlauf zu versuchen).
    /// </summary>
    private bool TrySeparatePinchLoopsPass(Dictionary<OrientedEdge, int> edges)
    {
        var degree = new Dictionary<int, int>();
        var outBySource = new Dictionary<int, List<OrientedEdge>>();
        foreach (var edge in edges.Keys)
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
                edges.Remove(firstOld, out int ownerFirst);
                var lastOld = loopEdges[^1];

                if (lastOld == firstOld)
                {
                    // Einzelne Kante bildet die gesamte Schleife (Vertex -> Vertex direkt, ein
                    // theoretischer Grenzfall): beide Enden auf den neuen Punkt umschreiben.
                    edges[new OrientedEdge(newIndex, newIndex)] = ownerFirst;
                    continue;
                }

                edges[new OrientedEdge(newIndex, firstOld.Target)] = ownerFirst;
                edges.Remove(lastOld, out int ownerLast);
                edges[new OrientedEdge(lastOld.Source, newIndex)] = ownerLast;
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
                        changed = true;
                }
            }
            if (changed) anyChange = true;
        } while (changed && guard-- > 0);
#if DEBUG
        if (anyChange) Diagnostics.SynchronizeCollinearPointsChanged++;
#endif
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
    /// <see cref="TryBuildAdjacency"/>-Fehlerpfad greift dann unverändert, kein Korrektheitsrisiko.
    /// </summary>
    private void TryResolveRedundantSyntheticEdges(BitSet participants)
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

            var minorityContour = SurfaceContours[owners[minorityIndex]];
            int syntheticEndpoint = minorityContour.SyntheticPointOrigins.ContainsKey(a) ? a
                : minorityContour.SyntheticPointOrigins.ContainsKey(b) ? b
                : -1;
            if (syntheticEndpoint < 0)
                continue;

            if (minorityContour.TryRevertSyntheticPoint(syntheticEndpoint))
            {
#if DEBUG
                Diagnostics.RedundantSyntheticEdgeResolved++;
#endif
            }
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
    /// und fällt weiterhin dem bestehenden <see cref="TryBuildAdjacency"/>-Fehlerpfad zu). Nach dem
    /// Kollaps hat der kanonische Punkt alle beteiligten Flächen als Nachbarn — ein gewöhnlicher
    /// Mehrflächen-Eckpunkt, den <see cref="TryRecalculateVertex"/> bereits korrekt verarbeitet.
    /// Sicherheitsnetz: erst bei ALLEN Ownern prüfen, ob <see cref="SurfaceContour.TryRemovePoint"/>
    /// dort strukturell möglich ist (Grad-2-Vorbedingung), bevor irgendeine Mutation committet wird
    /// — scheitert es für auch nur einen Owner, bleibt die Kante komplett unangetastet.
    /// </summary>
    private void TryCollapseShortPinchEdges(BitSet participants)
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

        var pointSpan = CollectionsMarshal.AsSpan(Points);
        foreach (var ((a, b), owners) in edgeOwners)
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
                continue;

            var d = pointSpan[b] - pointSpan[a];
            double lengthSquared = d.GetElement(0) * d.GetElement(0) + d.GetElement(1) * d.GetElement(1) + d.GetElement(2) * d.GetElement(2);
            if (lengthSquared >= Precision.PinchEdgeThreshold * Precision.PinchEdgeThreshold)
                continue;

            // a < b (Schlüssel-Normalisierung oben) — a als kanonischen Punkt behalten, b entfernen.
            // Erst bei ALLEN Ownern die Machbarkeit prüfen, bevor irgendeine Mutation committet wird.
            bool allRemovable = true;
            foreach (int s in owners)
            {
                if (!SurfaceContours[s].CanRemovePoint(b))
                {
                    allRemovable = false;
                    break;
                }
            }
            if (!allRemovable)
                continue;

            foreach (int s in owners)
            {
                SurfaceContours[s].TryRemovePoint(b);
            }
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
    /// dann bleibt die Kante unverändert und der bestehende <see cref="TryBuildAdjacency"/>-Fehlerpfad
    /// greift wie bisher.
    /// </summary>
    private void TryResolveLongPinchEdges(BitSet participants)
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

            SurfaceContours[wallOwner].TrySplitEdgeAt(a, b, newIndex);
            SurfaceContours[aSideOwner].TryRenamePoint(b, newIndex);
            SurfaceContours[bSideOwner].TryRenamePoint(a, newIndex);
#if DEBUG
            Diagnostics.LongPinchResolved++;
#endif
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
    /// Baut den Adjazenzgraphen zwischen allen teilnehmenden Flächen EINMALIG aus deren (bereits
    /// kollinear-synchronisierten) Kantenmengen auf: Schlüssel ist das ungerichtete Vertex-Paar
    /// jeder Kante. Ein korrekter, geschlossener 2-Manifold-Rand hat pro Schlüssel genau zwei
    /// Einträge (die zwei angrenzenden Flächen); aus deren relativer Richtung ergibt sich, ob genau
    /// eine der beiden Flächen gespiegelt werden muss, um konsistent zum Nachbarn zu passen. Mehr
    /// als zwei Einträge am selben Schlüssel (echter Non-Manifold-Fund, zuvor unsichtbar) oder
    /// mehrere gemeinsame Kanten desselben Flächenpaars mit widersprüchlicher Parität werden als
    /// Konflikt gemeldet, statt (wie zuvor) stillschweigend eine zufällig zuerst gefundene Kante
    /// gewinnen zu lassen.
    /// </summary>
    private bool TryBuildAdjacency(
        BitSet participants,
        out Dictionary<int, List<(int Neighbor, bool Flip)>> adjacency,
        out int conflictA,
        out int conflictB)
    {
        adjacency = new Dictionary<int, List<(int, bool)>>();
        conflictA = -1;
        conflictB = -1;

        var edgeOwners = new Dictionary<(int, int), (int Surface, bool Dir, int Count)>();
        var pairFlip = new Dictionary<(int, int), bool>();

        foreach (int s in participants)
        {
            foreach (var edge in SurfaceContours[s].Edges)
            {
                bool dir = edge.Source < edge.Target;
                var key = dir ? (edge.Source, edge.Target) : (edge.Target, edge.Source);

                if (!edgeOwners.TryGetValue(key, out var owner))
                {
                    edgeOwners[key] = (s, dir, 1);
                    continue;
                }

                if (owner.Count >= 2)
                {
                    // Dritter (oder weiterer) Eintrag für dasselbe Vertex-Paar: echter
                    // Non-Manifold-Fund (mehr als zwei Flächen teilen sich dieselbe Kante).
                    edgeOwners[key] = (owner.Surface, owner.Dir, owner.Count + 1);
                    conflictA = owner.Surface;
                    conflictB = s;
#if DEBUG
                    Diagnostics.NonManifoldConflicts++;
#endif
                    return false;
                }

                edgeOwners[key] = (owner.Surface, owner.Dir, 2);

                // Gleiche Richtung relativ zum (min,max)-Schlüssel = beide Flächen durchlaufen die
                // Kante aktuell in derselben absoluten Richtung = inkonsistent, eine muss gespiegelt
                // werden. Entgegengesetzte Richtung = bereits korrekt zueinander orientiert.
                bool flip = owner.Dir == dir;
                var pairKey = owner.Surface < s ? (owner.Surface, s) : (s, owner.Surface);
                if (pairFlip.TryGetValue(pairKey, out bool existingFlip))
                {
                    if (existingFlip != flip)
                    {
                        // Zwei gemeinsame Kanten desselben Flächenpaars widersprechen sich in der
                        // geforderten Parität — echter, hier lokal erkannter Orientierungskonflikt.
                        conflictA = pairKey.Item1;
                        conflictB = pairKey.Item2;
#if DEBUG
                        Diagnostics.PairFlipConflicts++;
#endif
                        return false;
                    }
                    continue;
                }

                pairFlip[pairKey] = flip;
                AddAdjacencyEntry(adjacency, owner.Surface, s, flip);
                AddAdjacencyEntry(adjacency, s, owner.Surface, flip);
            }
        }

        return true;
    }

    private static void AddAdjacencyEntry(Dictionary<int, List<(int, bool)>> adjacency, int from, int to, bool flip)
    {
        if (!adjacency.TryGetValue(from, out var list))
        {
            list = new List<(int, bool)>(4);
            adjacency[from] = list;
        }
        list.Add((to, flip));
    }

    /// <summary>
    /// Legt die Orientierung jeder teilnehmenden Fläche konsistent über den gesamten
    /// Adjazenzgraphen fest (<see cref="TryBuildAdjacency"/>), statt sie — wie zuvor — Fläche für
    /// Fläche anhand der zufälligen Aufzählungsreihenfolge einer <c>HashSet&lt;OrientedEdge&gt;</c>
    /// zu erraten. Eine BFS pro Zusammenhangskomponente (Stil aus <c>Triangulation.Faces.cs</c>,
    /// <c>Queue&lt;int&gt;</c> + <see cref="BitSet"/>) propagiert einen Flip-Status von einer
    /// Ground-Fläche (Flip <c>false</c>) aus; unbesuchte Flächen nach Abschluss einer Komponente
    /// starten eine neue BFS. Trifft die BFS eine bereits besuchte Fläche über eine andere
    /// Graphkante erneut, wird nur noch Konsistenz geprüft — ein Widerspruch ist ein echter,
    /// lokalisierbarer Orientierungskonflikt (heute durch die alte Walk-Reihenfolge zufällig an
    /// einer unbeteiligten dritten Fläche sichtbar geworden statt hier).
    /// </summary>
    private bool TryPropagateOrientation(
        BitSet participants,
        BitSet grounds,
        Dictionary<int, List<(int Neighbor, bool Flip)>> adjacency,
        out int conflictA,
        out int conflictB)
    {
        conflictA = -1;
        conflictB = -1;

        var flipOf = new bool[SurfaceTypes.Count];
        var visited = new BitSet();
        var remaining = participants.Clone();
        var queue = new Queue<int>(participants.Count);

        while (remaining.Any)
        {
            var groundSeeds = grounds.Intersect(remaining);
            if (!groundSeeds.TryGetFirst(out int root))
            {
                remaining.TryGetFirst(out root);
            }

            flipOf[root] = false;
            visited.Add(root);
            remaining.Remove(root);
            queue.Enqueue(root);

            while (queue.TryDequeue(out int current))
            {
                if (!adjacency.TryGetValue(current, out var neighbors))
                    continue;

                foreach (var (neighbor, flip) in neighbors)
                {
                    bool expectedFlip = flipOf[current] ^ flip;
                    if (visited.Contains(neighbor))
                    {
                        if (flipOf[neighbor] != expectedFlip)
                        {
                            conflictA = current;
                            conflictB = neighbor;
                            return false;
                        }
                        continue;
                    }

                    flipOf[neighbor] = expectedFlip;
                    visited.Add(neighbor);
                    remaining.Remove(neighbor);
                    queue.Enqueue(neighbor);
                }
            }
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

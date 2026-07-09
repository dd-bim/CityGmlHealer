using CityGmlGeometry;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

public sealed partial class Triangulation
{
    private readonly List<(int a, int b)> _transversalEdges = new(16);
    private readonly Queue<int> _flipQueue = new(16);
    private readonly HashSet<int> _flipQueued = new(16);
    private readonly Queue<int> _delaunayQueue = new(16);
    private readonly HashSet<int> _delaunayQueued = new(16);

    /// <summary>
    /// Array-Portierung von <see cref="Partition.TryConstraintSegment"/> (dort
    /// <c>Partition.Triangulation.cs:397-440</c>): versucht, eine direkte Kante zwischen
    /// <paramref name="source"/> und <paramref name="target"/> per reinem Kantenflippen begehbar zu
    /// machen, ohne neue Vertices einzufügen. Schlägt das fehl (z. B. weil eine kreuzende Kante
    /// nicht flippbar ist, etwa weil sie selbst fixiert ist), muss der Aufrufer stattdessen auf den
    /// DCEL-Fallback (<see cref="Partition.InsertConstraintSegment"/>) zurückfallen — oder, für den
    /// häufigeren Fall eines echten Kantenschnitts, <see cref="TryConstrainSegmentSnapped"/> nutzen.
    /// </summary>
    public bool TryConstrainSegment(int source, int target) => TryConstrainSegmentCore(source, target, out _);

    /// <summary>
    /// Kern von <see cref="TryConstrainSegment"/>, zusätzlich mit Angabe der konkreten blockierenden
    /// fixierten Kante (<paramref name="blockingFixedEdge"/>, <c>-1</c> wenn keine gefunden wurde),
    /// falls der Grund des Scheiterns ein echter, unflippbarer Kantenschnitt war. Ermöglicht
    /// <see cref="TryConstrainSegmentSnapped"/>, gezielt genau dort per Snap-Rounding einen neuen
    /// Vertex einzufügen, ohne die Walk-Logik ein zweites Mal zu implementieren.
    /// </summary>
    private bool TryConstrainSegmentCore(int source, int target, out int blockingFixedEdge)
    {
        blockingFixedEdge = -1;
        if (source == target) return true;

        var src = _points[source];
        var tgt = _points[target];

        _transversalEdges.Clear();

        if (!GetTransversalsAndConstrainCollinear(src, tgt, source, target, out bool skippedConstraint, out blockingFixedEdge))
            return false;

        if (_transversalEdges.Count > 0 && !TryClearSegmentPath(src, tgt))
        {
            blockingFixedEdge = -1;
            return false;
        }

        bool done = !skippedConstraint;
        foreach (var (va, vb) in _transversalEdges)
        {
            var pa = _points[va];
            var pb = _points[vb];
            if (IsCollinearWith(src, tgt, pa, pb))
            {
                MarkFixed(FindEdge(va, vb));
            }
            else
            {
                done &= !OtherCrossesLine(src, tgt, pa, pb);
            }
        }

        EnforceDelaunay();

        if (done) blockingFixedEdge = -1;
        return done;
    }

    /// <summary>
    /// Array-Portierung von <see cref="Partition.GetTransversalsAndConstrainCollinear"/>: läuft von
    /// <paramref name="source"/> in Richtung <paramref name="target"/>, folgt dabei bereits
    /// kollinear liegenden Kanten direkt (markiert sie sofort als Constraint), und sammelt für den
    /// restlichen Weg alle das Zielsegment kreuzenden Kanten als Vertex-Paare in
    /// <see cref="_transversalEdges"/> zur späteren Flip-Bereinigung durch
    /// <see cref="TryClearSegmentPath"/>. Merkt sich in <paramref name="blockingFixedEdge"/> die
    /// erste angetroffene, bereits fixierte Kante, die den direkten Weg blockiert (für
    /// <see cref="TryConstrainSegmentSnapped"/>) — nur die erste, da diese für einen iterativen
    /// Snap-Rounding-Versuch genügt.
    /// </summary>
    private bool GetTransversalsAndConstrainCollinear(
        Vector128<long> src, Vector128<long> tgt,
        int source, int target, out bool skippedConstraint, out int blockingFixedEdge)
    {
        skippedConstraint = false;
        blockingFixedEdge = -1;
        int guard = (TriangleCount * 2) + 16;
        bool onVertex = true;
        int currRight = -1;

        while (guard-- > 0)
        {
            if (onVertex)
            {
                while (TryFindRightIncident(source, src, tgt, out currRight))
                {
                    MarkFixed(currRight);
                    source = Dest(currRight);
                    if (source == target) return true;
                }
            }

            int dest = Dest(currRight);
            if (dest == target) return true;

            int sign = DeterminantSign(_points[dest], src, tgt);

            if (sign == 0)
            {
                if (onVertex) MarkFixed(currRight);
                source = dest;
                if (source == target) return true;
                onVertex = true;
                continue;
            }

            int exitSide = sign > 0 ? currRight : NextEdge(currRight);
            int entrySide = Twin(exitSide);

            if (IsGhostTriangle(TriangleOf(exitSide)) || IsGhostTriangle(TriangleOf(entrySide)))
                return _transversalEdges.Count > 0;

            if (!(IsFixedEdge(exitSide) || IsFixedEdge(entrySide)))
            {
                _transversalEdges.Add((Origin(entrySide), Dest(entrySide)));
            }
            else
            {
                skippedConstraint = true;
                if (blockingFixedEdge < 0)
                    blockingFixedEdge = IsFixedEdge(exitSide) ? exitSide : entrySide;
            }

            onVertex = false;
            currRight = NextEdge(entrySide);
        }

        return guard < 0
            ? throw new InvalidOperationException(
                $"GetTransversalsAndConstrainCollinear: infinite loop detected walking from {source} to {target} " +
                "(corrupted mesh topology or degenerate geometry).")
            : _transversalEdges.Count > 0;
    }

    /// <summary>
    /// Array-Portierung von <see cref="Partition.RightIncident(Vertex, Vector128{long}, Vector128{long}, out HalfEdge)"/>:
    /// findet die im Uhrzeigersinn am weitesten rechts liegende, von <paramref name="vertex"/>
    /// ausgehende Kante relativ zur Richtung src→tgt (oder eine kollineare Kante in derselben
    /// Richtung). Kanten, die auf den Ghost-Vertex zeigen, werden bei der Stern-Rotation
    /// übersprungen (<see cref="SkipGhost"/>), da sie keine sinnvolle Koordinate haben.
    /// </summary>
    private bool TryFindRightIncident(int vertex, Vector128<long> src, Vector128<long> tgt, out int right)
    {
        int start = SkipGhost(_vertexIncident[vertex]);
        int curr = start;
        var (currSrc, currTgt) = Segment(curr);
        int startOrientation = GetOrientation(src, tgt, currSrc, currTgt, out bool startSameDir);

        if (startOrientation == 0 && startSameDir)
        {
            right = start;
            return true;
        }

        int lastOrientation = startOrientation;
        do
        {
            curr = SkipGhost(RightOf(curr));
            (currSrc, currTgt) = Segment(curr);
            int currOrientation = GetOrientation(src, tgt, currSrc, currTgt, out bool sameDirection);
            if (currOrientation == 0 && sameDirection)
            {
                right = curr;
                return true;
            }
            if (lastOrientation > 0 && currOrientation <= 0)
            {
                right = curr;
                return false;
            }
            lastOrientation = currOrientation;
        } while (curr != start);

        if (lastOrientation > 0 && startOrientation <= 0)
        {
            right = start;
            return false;
        }

        throw new InvalidOperationException(
            $"TryFindRightIncident: no right-incident edge found for vertex {vertex} (topology corruption).");
    }

    /// <summary>
    /// Array-Portierung von <see cref="Partition.TryClearSegmentPath"/>: versucht iterativ, alle von
    /// <see cref="GetTransversalsAndConstrainCollinear"/> gesammelten kreuzenden Kanten wegzuflippen,
    /// bis keine mehr das Zielsegment kreuzt. Referenziert Kanten über Vertex-Paare statt über rohe
    /// Kanten-Ids: ein Flip verschiebt die 4 Randkanten des betroffenen Vierecks ggf. auf andere
    /// Dreiecks-Slots (siehe <see cref="FindEdge"/>), ihr Vertex-Paar bleibt aber stabil.
    /// </summary>
    private bool TryClearSegmentPath(Vector128<long> src, Vector128<long> tgt)
    {
        _flipQueue.Clear();
        _flipQueued.Clear();

        // Wichtig: über INDIZES in _transversalEdges verfolgen, nicht über die Vertex-Paare selbst.
        // Ein Flip aktualisiert _transversalEdges[idx] auf das neue Paar (siehe unten) — genau wie im
        // DCEL-Original, wo ein Flip die Origin/Destination des GLEICHEN HalfEdge-Objekts umbiegt, statt
        // ein neues Objekt zu erzeugen: der abschließende Kreuzungs-Check in TryConstrainSegment muss den
        // AKTUELLEN Zustand jedes Transversal-Eintrags sehen, nicht dessen längst überholtes Ursprungspaar.
        for (int idx = 0; idx < _transversalEdges.Count; idx++)
        {
            if (_flipQueued.Add(idx)) _flipQueue.Enqueue(idx);
        }

        int maxAttempts = _transversalEdges.Count * _transversalEdges.Count;
        int attemptCount = 0;

        while (_flipQueue.Count > 0 && attemptCount++ < maxAttempts)
        {
            int progress = 0;
            int roundCount = _flipQueue.Count;

            for (int i = 0; i < roundCount; i++)
            {
                int idx = _flipQueue.Dequeue();
                _flipQueued.Remove(idx);

                var (va, vb) = _transversalEdges[idx];
                var pa = _points[va];
                var pb = _points[vb];

                if (!OtherCrossesLine(src, tgt, pa, pb))
                    continue;

                int edge = FindEdge(va, vb);
                if (FlipSide(edge, delaunay: false, out int newEdge))
                {
                    progress++;
                    int nva = Origin(newEdge), nvb = Dest(newEdge);
                    _transversalEdges[idx] = (nva, nvb);
                    if (OtherCrossesLine(src, tgt, _points[nva], _points[nvb]) && _flipQueued.Add(idx))
                    {
                        _flipQueue.Enqueue(idx);
                    }
                }
                else
                {
                    if (_flipQueued.Add(idx)) _flipQueue.Enqueue(idx);
                }
            }

            if (progress == 0) break;
        }

        return _flipQueue.Count == 0;
    }

    /// <summary>
    /// Array-Portierung von <see cref="Partition.FlipSide"/>: flippt die Kante <paramref name="edge"/>
    /// (a→b, mit Nachbardreiecken (a,b,c) und (b,a,d)) zur neuen Diagonale (d,c), falls zulässig.
    /// Beide beteiligten Dreiecks-Slots werden komplett neu beschrieben (nicht nur rotiert), daher
    /// müssen die vier Rand-Kanten des Vierecks (b→c, c→a, a→d, d→b) — deren Twin- UND Fixed-Status
    /// unverändert an ihrem jeweils neuen Slot weiterleben muss — VOR dem Überschreiben gesichert
    /// werden. <paramref name="newDiagonal"/> liefert eine der beiden neuen Kanten (d→c oder c→d)
    /// zur Weiterverwendung durch den Aufrufer (<see cref="TryClearSegmentPath"/>).
    /// </summary>
    private bool FlipSide(int edge, bool delaunay, out int newDiagonal)
    {
        int t1 = TriangleOf(edge);
        int twinEdge = Twin(edge);
        int t2 = TriangleOf(twinEdge);

        newDiagonal = -1;

        if (IsFixedEdge(edge) || IsFixedEdge(twinEdge) || t1 == t2 || IsGhostTriangle(t1) || IsGhostTriangle(t2))
            return false;

        int eBC = NextEdge(edge);
        int eCA = PrevEdge(edge);
        int eAD = NextEdge(twinEdge);
        int eDB = PrevEdge(twinEdge);

        int a = Origin(edge), b = Dest(edge);
        int c = Dest(eBC);
        int d = Dest(eAD);

        var pa = _points[a]; var pb = _points[b]; var pc = _points[c]; var pd = _points[d];

        if (delaunay)
        {
            if (!pd.MustFlipDelaunay(pa, pb, pc)) return false;
        }
        else
        {
            if (!(IsCCW(pc, pa, pd) && IsCCW(pd, pb, pc))) return false;
        }

        int twinBC = Twin(eBC);
        int twinCA = Twin(eCA);
        int twinAD = Twin(eAD);
        int twinDB = Twin(eDB);
        bool fixedBC = IsFixedEdge(eBC);
        bool fixedCA = IsFixedEdge(eCA);
        bool fixedAD = IsFixedEdge(eAD);
        bool fixedDB = IsFixedEdge(eDB);

        int t1Base = t1 * 3;
        int t2Base = t2 * 3;

        _triVerts[t1Base + 0] = d; _triVerts[t1Base + 1] = c; _triVerts[t1Base + 2] = a;
        _triVerts[t2Base + 0] = c; _triVerts[t2Base + 1] = d; _triVerts[t2Base + 2] = b;

        int newDC = t1Base + 0; // d -> c
        int newCA = t1Base + 1; // c -> a
        int newAD = t1Base + 2; // a -> d
        int newCD = t2Base + 0; // c -> d
        int newDB = t2Base + 1; // d -> b
        int newBC = t2Base + 2; // b -> c

        SetTwin(newDC, newCD);
        SetTwin(newCA, twinCA);
        SetTwin(newAD, twinAD);
        SetTwin(newDB, twinDB);
        SetTwin(newBC, twinBC);

        SetFixedBit(newDC, false);
        SetFixedBit(newCD, false);
        SetFixedBit(newCA, fixedCA);
        SetFixedBit(newAD, fixedAD);
        SetFixedBit(newDB, fixedDB);
        SetFixedBit(newBC, fixedBC);

        _vertexIncident[a] = newAD;
        _vertexIncident[b] = newBC;
        _vertexIncident[c] = newCA;
        _vertexIncident[d] = newDC;

        EnqueueDelaunayCheck(newCA);
        EnqueueDelaunayCheck(newAD);
        EnqueueDelaunayCheck(newDB);
        EnqueueDelaunayCheck(newBC);

        newDiagonal = newDC;
        return true;
    }

    private void SetFixedBit(int edge, bool value)
    {
        if (value) _fixedEdges.Add(edge);
        else _fixedEdges.Remove(edge);
    }

    private void EnqueueDelaunayCheck(int edge)
    {
        if (_delaunayQueued.Add(edge)) _delaunayQueue.Enqueue(edge);
    }

    /// <summary>
    /// Array-Portierung von <see cref="Partition.EnforceDelaunay"/>: arbeitet die von
    /// <see cref="FlipSide"/> befüllte Warteschlange ab, bis lokal wieder überall die
    /// Delaunay-Bedingung gilt (außerhalb fixierter Kanten).
    /// </summary>
    private void EnforceDelaunay()
    {
        while (_delaunayQueue.TryDequeue(out int e))
        {
            _delaunayQueued.Remove(e);
            FlipSide(e, delaunay: true, out _);
        }
    }

    /// <summary>
    /// Snap-Rounding-Variante von <see cref="TryConstrainSegment"/>: löst — anders als diese — auch
    /// den Fall, dass die einzufügende Kante eine bereits fixierte Kante wirklich kreuzt (echter
    /// Kantenschnitt), indem der Schnittpunkt aufs Integer-Gitter gerundet und als echter neuer
    /// Vertex eingefügt wird (<see cref="TrySnapInsertOnEdge"/>), statt wie
    /// <see cref="Partition.InsertConstraintSegment"/> exakte <see cref="Fraction"/>-Zwischenpunkte
    /// zu halten. Läuft iterativ von <paramref name="source"/> Richtung <paramref name="target"/>,
    /// materialisiert bei jedem Blocker einen neuen Punkt und macht von dort weiter — jeder
    /// Fortschrittsschritt läuft wieder durch <see cref="TryConstrainSegmentCore"/>, sodass ein durch
    /// Rundung entstandenes Folgeproblem automatisch von der nächsten Iteration mit erkannt wird,
    /// ohne eine eigene Simplizitäts-/Monotonie-Prüfung am Ende. Schlägt irgendein Guard fehl
    /// (Schnittpunkt liegt nach Rundung nicht mehr auf der blockierenden Kante, oder der
    /// Fortschritts-Guard läuft ab), liefert diese Methode <c>false</c> — der Aufrufer
    /// (<see cref="SurfaceCheck"/>) fällt dann wie gehabt für die gesamte Surface auf den
    /// bestehenden <see cref="Partition"/>-Pfad zurück.
    /// </summary>
    public bool TryConstrainSegmentSnapped(int source, int target)
    {
        int guard = (TriangleCount * 2) + 16;

        while (source != target)
        {
            if (guard-- <= 0)
            {
#if DEBUG
                Diagnostics.GuardExhausted++;
#endif
                return false;
            }

            if (TryConstrainSegmentCore(source, target, out int blockingFixedEdge))
                return true;

            if (blockingFixedEdge < 0)
                return false; // anderer Fehlschlag (kein Schnittpunkt-Fall) -> regulärer Fallback

#if DEBUG
            Diagnostics.BlockingEdgeFound++;
#endif
            if (!TrySnapInsertOnEdge(blockingFixedEdge, source, target, out int p))
            {
#if DEBUG
                Diagnostics.SnapGuardFailed++;
#endif
                return false; // Guard getroffen -> regulärer Fallback
            }

            if (!TryConstrainSegmentCore(source, p, out _))
            {
#if DEBUG
                Diagnostics.PostSnapHopFailed++;
#endif
                return false; // sollte nach dem Split trivial gelingen; falls nicht: Fallback
            }

#if DEBUG
            Diagnostics.SnapSucceeded++;
#endif
            source = p;
        }

        return true;
    }

#if DEBUG
    /// <summary>Temporäre Batch-Diagnose zur Messung, wie oft Snap-Rounding tatsächlich greift.</summary>
    public static class Diagnostics
    {
        public static int BlockingEdgeFound;
        public static int SnapSucceeded;
        public static int SnapGuardFailed;
        public static int PostSnapHopFailed;
        public static int GuardExhausted;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation.TryConstrainSegmentSnapped Diagnostics ===");
            Console.WriteLine($"  Blockierende fixierte Kante gefunden (Schnittpunkt-Fall): {BlockingEdgeFound}");
            Console.WriteLine($"  Snap erfolgreich (Vertex eingefügt): {SnapSucceeded}");
            Console.WriteLine($"  Snap-Guard getroffen (Fallback auf Partition): {SnapGuardFailed}");
            Console.WriteLine($"  Folge-Hop nach Snap fehlgeschlagen (Fallback): {PostSnapHopFailed}");
            Console.WriteLine($"  Fortschritts-Guard erschöpft (Fallback): {GuardExhausted}");
        }
    }
#endif

    /// <summary>
    /// Berechnet den exakten Schnittpunkt von <paramref name="source"/>→<paramref name="target"/>
    /// mit der blockierenden fixierten Kante <paramref name="blockingEdge"/>
    /// (<see cref="VectorExtensions.Intersect"/>, exakte rationale Position), rundet ihn aufs
    /// Integer-Gitter (<see cref="Fraction.PointAt"/> liefert den exakten interpolierten Punkt
    /// direkt im Gitterraum, keine Rückrechnung über <c>min</c>/<c>scaleToInteger</c> nötig) und
    /// fügt ihn — nach bestandenen Guards — per <see cref="SplitFixedEdgeAt"/> als echten Vertex
    /// ein. Guard 1 (Kollision mit einem vorhandenen Endpunkt) behebt gezielt dieselbe Bug-Klasse
    /// wie der dokumentierte, unbehobene Bug in <see cref="Partition.InsertConstraintSegment"/>
    /// (dort fehlt genau dieser Guard, was dort zu einer Endlosschleife führen kann).
    /// </summary>
    private bool TrySnapInsertOnEdge(int blockingEdge, int source, int target, out int newVertex)
    {
        newVertex = -1;

        var src = _points[source];
        var tgt = _points[target];
        int edgeOriginV = Origin(blockingEdge);
        int edgeDestV = Dest(blockingEdge);
        var edgeSrc = _points[edgeOriginV];
        var edgeTgt = _points[edgeDestV];

        if (!Intersect(src, tgt, edgeSrc, edgeTgt, out _, out Fraction posOnEdge))
            return false;

        Vector128<double> exactPoint = posOnEdge.PointAt(edgeSrc, edgeTgt);
        Vector128<long> snapped = Vector128.ConvertToInt64(Vector128.Round(exactPoint));

        // Guard 1: Kollision mit einem der beiden Endpunkte der blockierenden Kante -> auf den
        // vorhandenen Vertex einrasten statt einen (geometrisch identischen) neuen anzulegen.
        if (snapped == edgeSrc) { newVertex = edgeOriginV; return true; }
        if (snapped == edgeTgt) { newVertex = edgeDestV; return true; }

        // Guard 2: der gerundete Punkt muss weiterhin exakt auf der blockierenden Kante liegen
        // (kollinear und echt zwischen ihren Endpunkten) -- sonst würde der Split eine entartete
        // oder falsch orientierte Geometrie erzeugen.
        if (DeterminantSign(edgeSrc, edgeTgt, snapped) != 0) return false;
        if (!IsPointOnSegment(edgeSrc, edgeTgt, snapped)) return false;

        newVertex = AppendVertex(snapped);
        SplitFixedEdgeAt(blockingEdge, newVertex);
        return true;
    }

    /// <summary>
    /// Normalisiert auf die tatsächlich fixierte Richtung von <paramref name="edge"/> (nur eine der
    /// beiden Richtungen trägt per Konvention das Fixed-Bit, siehe <see cref="MarkFixed"/>) und
    /// delegiert an den gemeinsamen Split-Kern <see cref="SplitEdgeAtVertex"/>. Für Aufrufer, die die
    /// Richtung schon kennen (z. B. <see cref="InsertPoint"/> beim noch unconstrained Aufbau, wo
    /// ohnehin keine Kante fixiert ist), ist die Normalisierung unnötig — die rufen
    /// <see cref="SplitEdgeAtVertex"/> direkt auf.
    /// </summary>
    private void SplitFixedEdgeAt(int edge, int v)
    {
        int e = IsFixedEdge(edge) ? edge : Twin(edge);
        SplitEdgeAtVertex(e, v);
    }

    /// <summary>
    /// Spaltet die Kante <paramref name="e"/> (a→b, mit Nachbardreiecken (a,b,c) und (b,a,d)) am
    /// neuen Vertex <paramref name="v"/> in a→v/v→b auf — Array-Äquivalent zu
    /// <see cref="Partition.SplitHalfedge"/>. Vereinfacht gegenüber diesem: beide Aufrufer
    /// (<see cref="SplitFixedEdgeAt"/> über <see cref="GetTransversalsAndConstrainCollinear"/>,
    /// <see cref="InsertPoint"/> über <see cref="Locate"/>) garantieren bereits, dass beide
    /// Nachbardreiecke echte (Nicht-Ghost-)Dreiecke sind — der Sonderfall „Nachbarseite ist die
    /// Exterior-Face" aus dem DCEL-Original entfällt deshalb. Twin- und Fixed-Bit-Übernahme der vier
    /// äußeren Randkanten folgt demselben Muster wie <see cref="FlipSide"/>; während des noch
    /// unconstrained Aufbaus (aufgerufen von <see cref="InsertPoint"/>) ist <c>_fixedEdges</c> leer,
    /// die Fixed-Bit-Übernahme liest dort also durchgehend <c>false</c>, was korrekt ist.
    /// </summary>
    private void SplitEdgeAtVertex(int e, int v)
    {
        int twinE = Twin(e);

        int t1 = TriangleOf(e);
        int t2 = TriangleOf(twinE);

        int eBC = NextEdge(e);
        int eCA = PrevEdge(e);
        int eAD = NextEdge(twinE);
        int eDB = PrevEdge(twinE);

        int a = Origin(e), b = Dest(e);
        int c = Dest(eBC);
        int d = Dest(eAD);

        int twinBC = Twin(eBC);
        int twinCA = Twin(eCA);
        int twinAD = Twin(eAD);
        int twinDB = Twin(eDB);
        bool fixedBC = IsFixedEdge(eBC);
        bool fixedCA = IsFixedEdge(eCA);
        bool fixedAD = IsFixedEdge(eAD);
        bool fixedDB = IsFixedEdge(eDB);
        bool fixedForward = IsFixedEdge(e);      // a->b
        bool fixedBackward = IsFixedEdge(twinE); // b->a

        int t3 = NewTriangle(v, b, c);
        int t4 = NewTriangle(v, a, d);

        int t1Base = t1 * 3;
        int t2Base = t2 * 3;
        int t3Base = t3 * 3;
        int t4Base = t4 * 3;

        _triVerts[t1Base + 0] = a; _triVerts[t1Base + 1] = v; _triVerts[t1Base + 2] = c;
        _triVerts[t2Base + 0] = b; _triVerts[t2Base + 1] = v; _triVerts[t2Base + 2] = d;
        // t3 = (v,b,c) und t4 = (v,a,d) sind bereits durch NewTriangle korrekt gesetzt.

        int newAV = t1Base + 0; // a -> v
        int newVC = t1Base + 1; // v -> c
        int newCA = t1Base + 2; // c -> a

        int newBV = t2Base + 0; // b -> v
        int newVD = t2Base + 1; // v -> d
        int newDB = t2Base + 2; // d -> b

        int newVB = t3Base + 0; // v -> b
        int newBC = t3Base + 1; // b -> c
        int newCV = t3Base + 2; // c -> v

        int newVA = t4Base + 0; // v -> a
        int newAD = t4Base + 1; // a -> d
        int newDV = t4Base + 2; // d -> v

        SetTwin(newCA, twinCA);
        SetTwin(newBC, twinBC);
        SetTwin(newAD, twinAD);
        SetTwin(newDB, twinDB);
        SetTwin(newVC, newCV);
        SetTwin(newAV, newVA);
        SetTwin(newVB, newBV);
        SetTwin(newVD, newDV);

        SetFixedBit(newCA, fixedCA);
        SetFixedBit(newBC, fixedBC);
        SetFixedBit(newAD, fixedAD);
        SetFixedBit(newDB, fixedDB);
        SetFixedBit(newVC, false);
        SetFixedBit(newCV, false);
        SetFixedBit(newVD, false);
        SetFixedBit(newDV, false);
        SetFixedBit(newAV, fixedForward);
        SetFixedBit(newVB, fixedForward);
        SetFixedBit(newBV, fixedBackward);
        SetFixedBit(newVA, fixedBackward);

        _vertexIncident[a] = newAV;
        _vertexIncident[v] = newVC;
        _vertexIncident[b] = newBC;
        _vertexIncident[c] = newCA;
        _vertexIncident[d] = newDB;

        EnqueueDelaunayCheck(newCA);
        EnqueueDelaunayCheck(newBC);
        EnqueueDelaunayCheck(newAD);
        EnqueueDelaunayCheck(newDB);

        EnforceDelaunay();
    }
}

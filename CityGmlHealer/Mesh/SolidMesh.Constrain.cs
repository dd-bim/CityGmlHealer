using CityGmlGeometry;

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Zwingt eine Randkante zwischen zwei bereits eingefügten Vertices in die Triangulation --
/// adaptiert aus der bewährten Vorgänger-Engine
/// (in der früheren Triangulation gab es dort kein
/// bekannter Fehler in der Flip-Logik selbst), zweistufig (Nutzer-Vorgabe):
/// <list type="number">
/// <item><see cref="TryConstrainSegment"/>: erst rein per Kantenflippen versuchen (<see cref="FlipSide"/>),
/// ohne neue Vertices -- deckt die überwiegende Mehrheit der Fälle ab.</item>
/// <item><see cref="TryConstrainSegmentSnapped"/>: nur wenn eine bereits FIXIERTE Kante den direkten
/// Weg wirklich blockiert (echter Kantenschnitt, kein bloßes Flip-Hindernis), wird am gerundeten
/// Schnittpunkt ein neuer Steiner-Vertex eingefügt und von dort weitergemacht.</item>
/// </list>
///
/// Korrektur ggü. dem Vorgänger beim Steiner-Punkt (Nutzer-Vorgabe): der Vorgänger verwarf den
/// gerundeten Schnittpunkt, wenn er nach unabhängiger Rundung von X/Y nicht mehr EXAKT kollinear mit
/// der blockierenden Kante war -- das schlägt in der Praxis regelmäßig fehl, weil ein exakt auf BEIDEN
/// Geraden liegender Gitterpunkt im Allgemeinen gar nicht existiert (das ist genau der Grund, warum
/// Snap-Rounding überhaupt nötig ist). <see cref="VectorExtensions.TryGetRoundedIntersection"/>
/// berechnet bereits den echten rationalen Schnittpunkt und rundet X/Y unabhängig auf die nächste
/// Gitterposition -- das ist bereits der Punkt mit der kleinstmöglichen Abweichung zu BEIDEN Geraden
/// gleichzeitig, eine nachträgliche Exakt-Kollinearitäts-Prüfung ist unnötig und kontraproduktiv.
/// Stattdessen prüft <see cref="TryInsertSteinerPointOnEdge"/> direkt die vier resultierenden
/// Dreiecke: eine ECHT falsche Orientierung (Rundung hat den Punkt über eine Nachbarkante gedrückt)
/// bleibt ein Fehlschlag, aber eine EXAKTE Kollinearität mit einer Nachbarkante (Fläche = 0, kein
/// Fehler -- der Punkt liegt dann einfach schon auf dieser Kante) wird durch Umleiten des Splits auf
/// genau diese Nachbarkante aufgelöst, statt je ein entartetes Dreieck anzulegen (Nutzer-Vorgabe).
/// </summary>
public sealed partial class SolidMesh
{
    private readonly List<(VertexId a, VertexId b)> _transversalEdges = new(16);
    // Reine 0-basierte Indizes IN _transversalEdges (kein Mesh-Identitätstyp).
    private readonly Queue<int> _flipQueue = new(16);
    private readonly HashSet<int> _flipQueued = new(16);
    private readonly Queue<HalfEdgeId> _delaunayQueue = new(16);
    private readonly HashSet<HalfEdgeId> _delaunayQueued = new(16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private HalfEdgeId SkipGhost(HalfEdgeId halfEdge)
    {
        while (DestVertex(halfEdge) == VertexId.Ghost) halfEdge = RightOf(halfEdge);
        return halfEdge;
    }

    /// <summary>Findet den aktuell fixierten Halbkantenindex zwischen zwei Vertices (in welcher Richtung auch immer das Fixed-Bit sitzt), oder <see cref="HalfEdgeId.None"/>.</summary>
    public HalfEdgeId FindFixedEdge(VertexId a, VertexId b)
    {
        var e = FindEdge(a, b);
        if (IsFixed(e)) return e;
        var twin = Twin(e);
        return IsFixed(twin) ? twin : HalfEdgeId.None;
    }

    /// <summary>
    /// Findet die aktuell existierende Kante zwischen zwei echten Vertices (in beliebiger Richtung)
    /// per Stern-Rotation um <paramref name="a"/>. Kanten-Ids sind rein positionell -- ein Flip
    /// verschiebt eine Kante ggf. auf einen anderen Slot, ihr Vertex-Paar bleibt aber stabil.
    /// </summary>
    private HalfEdgeId FindEdge(VertexId a, VertexId b)
    {
        var start = SkipGhost(_vertexIncident[a]);
        var curr = start;
        int guard = TriangleCount + 16;
        do
        {
            if (DestVertex(curr) == b) return curr;
            curr = SkipGhost(RightOf(curr));
        } while (curr != start && guard-- > 0);

        throw new InvalidOperationException($"FindEdge: no edge between vertices {a} and {b} found (corrupted topology or stale reference).");
    }

    /// <summary>
    /// Phase 1: versucht, eine direkte Kante zwischen <paramref name="source"/> und
    /// <paramref name="target"/> per reinem Kantenflippen begehbar zu machen, ohne neue Vertices
    /// einzufügen. Schlägt das fehl, weil eine kreuzende Kante bereits selbst fixiert ist (echter
    /// Kantenschnitt), nutzt <see cref="TryConstrainSegmentSnapped"/> stattdessen Phase 2.
    /// </summary>
    public bool TryConstrainSegment(VertexId source, VertexId target) => TryConstrainSegmentCore(source, target, out _);

    private bool TryConstrainSegmentCore(VertexId source, VertexId target, out HalfEdgeId blockingFixedEdge)
    {
        blockingFixedEdge = HalfEdgeId.None;
        if (source == target) return true;

        var src = _gridPointOf[source];
        var tgt = _gridPointOf[target];

        _transversalEdges.Clear();

        if (!GetTransversalsAndConstrainCollinear(src, tgt, source, target, out bool skippedConstraint, out blockingFixedEdge))
            return false;

        if (_transversalEdges.Count > 0 && !TryClearSegmentPath(src, tgt))
        {
            blockingFixedEdge = HalfEdgeId.None;
            return false;
        }

        bool done = !skippedConstraint;
        foreach (var (va, vb) in _transversalEdges)
        {
            var pa = _gridPointOf[va];
            var pb = _gridPointOf[vb];
            if (IsCollinearWith(src, tgt, pa, pb))
            {
                SetFixed(FindEdge(va, vb), true);
            }
            else
            {
                done &= !OtherCrossesLine(src, tgt, pa, pb);
            }
        }

        EnforceDelaunay();

        if (done) blockingFixedEdge = HalfEdgeId.None;
        return done;
    }

    /// <summary>
    /// Läuft von <paramref name="source"/> in Richtung <paramref name="target"/>, folgt dabei bereits
    /// kollinear liegenden Kanten direkt (markiert sie sofort als Constraint), und sammelt für den
    /// restlichen Weg alle das Zielsegment kreuzenden Kanten als Vertex-Paare in
    /// <see cref="_transversalEdges"/> zur späteren Flip-Bereinigung. Merkt sich in
    /// <paramref name="blockingFixedEdge"/> die erste angetroffene, bereits fixierte Kante, die den
    /// direkten Weg blockiert.
    /// </summary>
    private bool GetTransversalsAndConstrainCollinear(
        Vector128<long> src, Vector128<long> tgt,
        VertexId source, VertexId target, out bool skippedConstraint, out HalfEdgeId blockingFixedEdge)
    {
        skippedConstraint = false;
        blockingFixedEdge = HalfEdgeId.None;
        int guard = (TriangleCount * 2) + 16;
        bool onVertex = true;
        var currRight = HalfEdgeId.None;

        while (guard-- > 0)
        {
            if (onVertex)
            {
                while (TryFindRightIncident(source, src, tgt, out currRight))
                {
                    SetFixed(currRight, true);
                    source = DestVertex(currRight);
                    if (source == target) return true;
                }
            }

            var dest = DestVertex(currRight);
            if (dest == target) return true;

            int sign = DeterminantSign(_gridPointOf[dest], src, tgt);

            if (sign == 0)
            {
                if (onVertex) SetFixed(currRight, true);
                source = dest;
                if (source == target) return true;
                onVertex = true;
                continue;
            }

            var exitSide = sign > 0 ? currRight : NextInTriangle(currRight);
            var entrySide = Twin(exitSide);

            // Segment-Walk hat die Hülle getroffen, bevor target erreicht wurde: Constraint ist
            // unvollständig. Früher soft-success bei _transversalEdges.Count > 0 erzeugte stille
            // Lücken (Winding-Rand ≠ Polygonrand → Pseudo-Löcher / unconstrained-boundary).
            if (IsGhostTriangle(TriangleOf(exitSide)) || IsGhostTriangle(TriangleOf(entrySide)))
                return false;

            if (!(IsFixed(exitSide) || IsFixed(entrySide)))
            {
                _transversalEdges.Add((OriginVertex(entrySide), DestVertex(entrySide)));
            }
            else
            {
                skippedConstraint = true;
                if (blockingFixedEdge == HalfEdgeId.None)
                    blockingFixedEdge = IsFixed(exitSide) ? exitSide : entrySide;
            }

            onVertex = false;
            currRight = NextInTriangle(entrySide);
        }

        return guard < 0
            ? throw new InvalidOperationException(
                $"GetTransversalsAndConstrainCollinear: infinite loop detected walking from {source} to {target} (corrupted mesh topology or degenerate geometry).")
            : _transversalEdges.Count > 0;
    }

    /// <summary>
    /// Findet die im Uhrzeigersinn am weitesten rechts liegende, von <paramref name="vertex"/>
    /// ausgehende Kante relativ zur Richtung src→tgt (oder eine kollineare Kante in derselben
    /// Richtung). Ghost-adjazente Kanten werden bei der Stern-Rotation übersprungen.
    /// </summary>
    private bool TryFindRightIncident(VertexId vertex, Vector128<long> src, Vector128<long> tgt, out HalfEdgeId right)
    {
        var start = SkipGhost(_vertexIncident[vertex]);
        var curr = start;
        var currSrc = _gridPointOf[OriginVertex(curr)];
        var currTgt = _gridPointOf[DestVertex(curr)];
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
            currSrc = _gridPointOf[OriginVertex(curr)];
            currTgt = _gridPointOf[DestVertex(curr)];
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

        throw new InvalidOperationException($"TryFindRightIncident: no right-incident edge found for vertex {vertex} (topology corruption).");
    }

    /// <summary>
    /// Versucht iterativ, alle von <see cref="GetTransversalsAndConstrainCollinear"/> gesammelten
    /// kreuzenden Kanten wegzuflippen, bis keine mehr das Zielsegment kreuzt. Referenziert Kanten über
    /// Vertex-Paare statt über rohe Kanten-Ids -- ein Flip verschiebt eine Kante ggf. auf einen
    /// anderen Dreiecks-Slot, ihr Vertex-Paar bleibt aber stabil.
    /// </summary>
    private bool TryClearSegmentPath(Vector128<long> src, Vector128<long> tgt)
    {
        _flipQueue.Clear();
        _flipQueued.Clear();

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
                var pa = _gridPointOf[va];
                var pb = _gridPointOf[vb];

                if (!OtherCrossesLine(src, tgt, pa, pb))
                    continue;

                var edge = FindEdge(va, vb);
                if (FlipSide(edge, delaunay: false, out var newEdge))
                {
                    progress++;
                    var nva = OriginVertex(newEdge);
                    var nvb = DestVertex(newEdge);
                    _transversalEdges[idx] = (nva, nvb);
                    if (OtherCrossesLine(src, tgt, _gridPointOf[nva], _gridPointOf[nvb]) && _flipQueued.Add(idx))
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
    /// Flippt die Kante <paramref name="edge"/> (a→b, mit Nachbardreiecken (a,b,c) und (b,a,d)) zur
    /// neuen Diagonale (d,c), falls zulässig. c/d sind unter der "gegenüber Ecke i"-Konvention direkt
    /// die rohen Eckwerte an den Slots <paramref name="edge"/>/Twin (siehe <see cref="SolidMesh"/>-Typ-Doku)
    /// -- kein Next/Prev-Umweg nötig, um den Apex zu finden.
    /// </summary>
    private bool FlipSide(HalfEdgeId edge, bool delaunay, out HalfEdgeId newDiagonal)
    {
        var t1 = TriangleOf(edge);
        var twinEdge = Twin(edge);
        var t2 = TriangleOf(twinEdge);

        newDiagonal = HalfEdgeId.None;

        if (IsFixed(edge) || IsFixed(twinEdge) || t1 == t2 || IsGhostTriangle(t1) || IsGhostTriangle(t2))
            return false;

        var eBC = NextInTriangle(edge);
        var eCA = PrevInTriangle(edge);
        var eAD = NextInTriangle(twinEdge);
        var eDB = PrevInTriangle(twinEdge);

        var a = OriginVertex(edge); var b = DestVertex(edge);
        var c = new VertexId(_triVerts[edge]);
        var d = new VertexId(_triVerts[twinEdge]);

        var pa = _gridPointOf[a]; var pb = _gridPointOf[b]; var pc = _gridPointOf[c]; var pd = _gridPointOf[d];

        if (delaunay)
        {
            if (!pd.MustFlipDelaunay(pa, pb, pc)) return false;
        }
        else
        {
            if (!(IsCCW(pc, pa, pd) && IsCCW(pd, pb, pc))) return false;
        }

        var twinBC = Twin(eBC);
        var twinCA = Twin(eCA);
        var twinAD = Twin(eAD);
        var twinDB = Twin(eDB);
        bool fixedBC = IsFixed(eBC);
        bool fixedCA = IsFixed(eCA);
        bool fixedAD = IsFixed(eAD);
        bool fixedDB = IsFixed(eDB);

        int t1Base = t1.Edge(0);
        int t2Base = t2.Edge(0);

        // Neue Diagonale d-c: t1'=(a,d,c) [gegenüber a die Kante d-c], t2'=(b,c,d).
        _triVerts[t1Base + 0] = a; _triVerts[t1Base + 1] = d; _triVerts[t1Base + 2] = c;
        _triVerts[t2Base + 0] = b; _triVerts[t2Base + 1] = c; _triVerts[t2Base + 2] = d;

        // t1: Ecke0(a) gegenüber d->c, Ecke1(d) gegenüber c->a, Ecke2(c) gegenüber a->d.
        HalfEdgeId newDC = new(t1Base + 0);
        HalfEdgeId newCA = new(t1Base + 1);
        HalfEdgeId newAD = new(t1Base + 2);
        // t2: Ecke0(b) gegenüber c->d, Ecke1(c) gegenüber d->b, Ecke2(d) gegenüber b->c.
        HalfEdgeId newCD = new(t2Base + 0);
        HalfEdgeId newDB = new(t2Base + 1);
        HalfEdgeId newBC = new(t2Base + 2);

        SetTwin(newDC, newCD);
        SetTwin(newCA, twinCA);
        SetTwin(newAD, twinAD);
        SetTwin(newDB, twinDB);
        SetTwin(newBC, twinBC);

        SetFixed(newDC, false);
        SetFixed(newCD, false);
        SetFixed(newCA, fixedCA);
        SetFixed(newAD, fixedAD);
        SetFixed(newDB, fixedDB);
        SetFixed(newBC, fixedBC);

        // Muss eine Halbkante mit ORIGIN = Vertex sein (siehe SolidMesh-Typ-Doku): newCA hat
        // Origin=c (nicht a), newAD hat Origin=a (nicht c) -- newAD/newCA sind also fuer a/c
        // vertauscht gegenueber einer naiven Lesart des Namens.
        _vertexIncident[a] = newAD;
        _vertexIncident[b] = newBC;
        _vertexIncident[c] = newCA;
        _vertexIncident[d] = newDB;

        EnqueueDelaunayCheck(newCA);
        EnqueueDelaunayCheck(newAD);
        EnqueueDelaunayCheck(newDB);
        EnqueueDelaunayCheck(newBC);

        newDiagonal = newDC;
        return true;
    }

    private void EnqueueDelaunayCheck(HalfEdgeId edge)
    {
        if (_delaunayQueued.Add(edge)) _delaunayQueue.Enqueue(edge);
    }

    /// <summary>Arbeitet die von <see cref="FlipSide"/> befüllte Warteschlange ab, bis lokal wieder überall die Delaunay-Bedingung gilt (außerhalb fixierter Kanten).</summary>
    private void EnforceDelaunay()
    {
        while (_delaunayQueue.TryDequeue(out var e))
        {
            _delaunayQueued.Remove(e);
            FlipSide(e, delaunay: true, out _);
        }
    }

    /// <summary>
    /// Phase 1+2 zusammen: löst -- anders als <see cref="TryConstrainSegment"/> -- auch den Fall, dass
    /// die einzufügende Kante eine bereits fixierte Kante wirklich kreuzt (echter Kantenschnitt),
    /// indem der Schnittpunkt aufs Integer-Gitter gerundet und als echter neuer Steiner-Vertex
    /// eingefügt wird. Läuft iterativ von <paramref name="source"/> Richtung <paramref name="target"/>,
    /// materialisiert bei jedem Blocker einen neuen Punkt und macht von dort weiter.
    /// </summary>
    public bool TryConstrainSegmentSnapped(VertexId source, VertexId target)
    {
        int guard = (TriangleCount * 2) + 16;

        while (source != target)
        {
            if (guard-- <= 0)
                return false;

            if (TryConstrainSegmentCore(source, target, out var blockingFixedEdge))
                return true;

            if (blockingFixedEdge == HalfEdgeId.None)
                return false;

            if (!TryInsertSteinerPointOnEdge(blockingFixedEdge, source, target, out var p))
                return false;

            if (!TryConstrainSegmentCore(source, p, out _))
                return false;

            source = p;
        }

        return true;
    }

    /// <summary>
    /// Berechnet den Schnittpunkt von <paramref name="source"/>→<paramref name="target"/> mit der
    /// blockierenden fixierten Kante <paramref name="blockingEdge"/>, gerundet auf den Gitterpunkt mit
    /// der kleinsten kombinierten Abweichung zu BEIDEN Geraden (<see cref="TryGetRoundedIntersection"/>
    /// berechnet das bereits direkt -- siehe Typ-Doku, warum eine nachträgliche
    /// Exakt-Kollinearitäts-Prüfung falsch wäre), und fügt ihn ein. Prüft dabei alle vier
    /// resultierenden Dreiecke (<see cref="ClassifySplit"/>): bei einer ECHT falschen Orientierung
    /// (Rundung hat den Punkt auf die falsche Seite einer Nachbarkante gedrückt) wird abgelehnt: bei
    /// EXAKTER Kollinearität mit einer Nachbarkante (Fläche wäre 0, kein Fehler -- der Punkt liegt
    /// dann einfach schon auf dieser Kante) wird stattdessen DIESE Kante gesplittet, kein
    /// entartetes Dreieck entsteht dadurch je.
    /// </summary>
    private bool TryInsertSteinerPointOnEdge(HalfEdgeId blockingEdge, VertexId source, VertexId target, out VertexId newVertex)
    {
        newVertex = VertexId.Ghost;

        var src = _gridPointOf[source];
        var tgt = _gridPointOf[target];
        var a = OriginVertex(blockingEdge);
        var b = DestVertex(blockingEdge);
        var edgeSrc = _gridPointOf[a];
        var edgeTgt = _gridPointOf[b];

        if (!TryGetRoundedIntersection(src, tgt, edgeSrc, edgeTgt, out Vector128<long> snapped))
            return false;

        // Kollision mit einem der vier Quadrat-Eckpunkte -> auf den vorhandenen Vertex einrasten
        // statt einen (geometrisch identischen) neuen anzulegen.
        var twinEdge = Twin(blockingEdge);

        // Die Kanten-/Delaunay-Flips zwischen der Entdeckung von blockingEdge (in
        // GetTransversalsAndConstrainCollinear) und diesem Aufruf (TryClearSegmentPath/
        // EnforceDelaunay in TryConstrainSegmentCore) koennen die lokale Topologie so weit
        // veraendern, dass die urspruenglich rein interne blockierende Kante inzwischen an ein
        // Ghost-Dreieck grenzt (Nutzer-Fund: KeyNotFoundException beim Zugriff auf _gridPointOf[
        // GhostVertex], da fuer den Ghost-Vertex nie ein Rasterpunkt registriert wird). Der
        // Vier-Eckpunkte-Rundungsvergleich setzt zwingend zwei ECHTE gegenueberliegende Vertices
        // voraus; ein Ghost-Nachbar bedeutet, dass der Punkt am aktuellen Flaechenrand liegt --
        // dort ist die Rundungsreparatur bewusst (noch) nicht automatisch moeglich (derselbe
        // Grundsatz wie beim redirectEdge-Ghost-Check weiter unten).
        if (IsGhostTriangle(TriangleOf(blockingEdge)) || IsGhostTriangle(TriangleOf(twinEdge)))
            return false;

        var c = new VertexId(_triVerts[blockingEdge]);
        var d = new VertexId(_triVerts[twinEdge]);
        var pc = _gridPointOf[c];
        var pd = _gridPointOf[d];
        if (snapped == edgeSrc) { newVertex = a; return true; }
        if (snapped == edgeTgt) { newVertex = b; return true; }
        if (snapped == pc) { newVertex = c; return true; }
        if (snapped == pd) { newVertex = d; return true; }

        // Vier Halbebenen-Tests (a,v,c) / (v,b,c) / (b,v,d) / (v,a,d) -- Vorzeichen statt bool, um
        // "echt falsch" (< 0) von "exakt kollinear" (== 0) zu unterscheiden.
        int signAvc = DeterminantSign(edgeSrc, snapped, pc);
        int signVbc = DeterminantSign(snapped, edgeTgt, pc);
        int signBvd = DeterminantSign(edgeTgt, snapped, pd);
        int signVad = DeterminantSign(snapped, edgeSrc, pd);

        if (signAvc < 0 || signVbc < 0 || signBvd < 0 || signVad < 0)
            return false; // echt falsch orientiert -- keine Rundungs-Reparatur moeglich

        // Kollinear mit genau einer Nachbarkante -> DIESE Kante splitten statt der urspruenglich
        // blockierenden. Reihenfolge/Wahl ist beliebig, falls (exotisch) mehrere gleichzeitig 0 sind --
        // das kann nur bei snapped==c oder snapped==d passieren, was die Guards oben bereits abfangen.
        var redirectEdge = signAvc == 0 ? PrevInTriangle(blockingEdge)
            : signVbc == 0 ? NextInTriangle(blockingEdge)
            : signBvd == 0 ? PrevInTriangle(twinEdge)
            : signVad == 0 ? NextInTriangle(twinEdge)
            : HalfEdgeId.None;

        if (redirectEdge != HalfEdgeId.None)
        {
            // Die Nachbarseite der Umleitungskante muss real sein (Split setzt zwei echte Dreiecke
            // voraus) -- ist sie Ghost, ist der Punkt auf dem aktuellen Flaechenrand, dort bewusst
            // (noch) nicht automatisch repariert.
            if (IsGhostTriangle(TriangleOf(Twin(redirectEdge))))
                return false;

            newVertex = AppendSteinerVertex(snapped);
            SplitEdgeAtVertex(redirectEdge, newVertex);
            return true;
        }

        newVertex = AppendSteinerVertex(snapped);
        SplitFixedEdgeAt(blockingEdge, newVertex);
        return true;
    }

    /// <summary>Materialisiert einen neuen Steiner-Vertex: Rasterpunkt -> 3D über die aktuelle Sitzungs-Ebene, neuer globaler Punktindex, sofort für die Sitzung registriert.</summary>
    private VertexId AppendSteinerVertex(Vector128<long> gridPoint)
    {
        var local2d = _sessionGrid.ToDouble(gridPoint);
        var global3d = _sessionPlane.ProjectToGlobal(local2d);
        var v = AddGeneratedVertex(global3d);
        RegisterGridPoint(v, gridPoint);
        return v;
    }

    /// <summary>Normalisiert auf die tatsächlich fixierte Richtung von <paramref name="edge"/> und delegiert an <see cref="SplitEdgeAtVertex"/>.</summary>
    private void SplitFixedEdgeAt(HalfEdgeId edge, VertexId v)
    {
        var e = IsFixed(edge) ? edge : Twin(edge);
        SplitEdgeAtVertex(e, v);
    }

    /// <summary>
    /// Spaltet die Kante <paramref name="e"/> (a→b, Nachbardreiecke (a,b,c)/(b,a,d)) am neuen Vertex
    /// <paramref name="v"/> in a→v/v→b auf. Für innere Constraints sind beide Nachbardreiecke real.
    /// Bei der Randangleichung darf das Twin-Dreieck ein Ghost sein; durch dessen feste Form
    /// <c>(b,a,Ghost)</c> erzeugt dieselbe Verdrahtung automatisch zwei Real- und zwei Ghost-Dreiecke,
    /// ohne einen Sonderfall in der Gegenüber-Ecke-Logik zu benötigen.
    /// </summary>
    private (HalfEdgeId first, HalfEdgeId second) SplitEdgeAtVertex(HalfEdgeId e, VertexId v)
    {
        var twinE = Twin(e);

        var t1 = TriangleOf(e);
        var t2 = TriangleOf(twinE);

        var eBC = NextInTriangle(e);
        var eCA = PrevInTriangle(e);
        var eAD = NextInTriangle(twinE);
        var eDB = PrevInTriangle(twinE);

        var a = OriginVertex(e); var b = DestVertex(e);
        var c = new VertexId(_triVerts[e]);
        var d = new VertexId(_triVerts[twinE]);

        var twinBC = Twin(eBC);
        var twinCA = Twin(eCA);
        var twinAD = Twin(eAD);
        var twinDB = Twin(eDB);
        bool fixedBC = IsFixed(eBC);
        bool fixedCA = IsFixed(eCA);
        bool fixedAD = IsFixed(eAD);
        bool fixedDB = IsFixed(eDB);
        bool fixedForward = IsFixed(e);       // a->b
        bool fixedBackward = IsFixed(twinE);  // b->a

        // t3 = (v,b,c), t4 = (v,a,d) -- dieselbe Vertex-Wahl wie im Vorgänger, hier nur unter der
        // "gegenüber Ecke i"-Konvention neu verdrahtet.
        var t3Base = AllocateTriangle(v, b, c, HalfEdgeId.None, HalfEdgeId.None, HalfEdgeId.None, _sessionSurface);
        var t4Base = AllocateTriangle(v, a, d, HalfEdgeId.None, HalfEdgeId.None, HalfEdgeId.None, _sessionSurface);

        int t1Base = t1.Edge(0);
        int t2Base = t2.Edge(0);

        // t1' = (a,v,c): Ecke0(a) gegenüber v->c, Ecke1(v) gegenüber c->a, Ecke2(c) gegenüber a->v.
        _triVerts[t1Base + 0] = a; _triVerts[t1Base + 1] = v; _triVerts[t1Base + 2] = c;
        // t2' = (b,v,d): Ecke0(b) gegenüber v->d, Ecke1(v) gegenüber d->b, Ecke2(d) gegenüber b->v.
        _triVerts[t2Base + 0] = b; _triVerts[t2Base + 1] = v; _triVerts[t2Base + 2] = d;
        // t3 = (v,b,c) [bereits durch AllocateTriangle gesetzt]: Ecke0(v) gegenüber b->c (= aussen,
        // war eBC), Ecke1(b) gegenüber c->v, Ecke2(c) gegenüber v->b.
        // t4 = (v,a,d) [bereits gesetzt]: Ecke0(v) gegenüber a->d (= aussen, war eAD), Ecke1(a)
        // gegenüber d->v, Ecke2(d) gegenüber v->a.

        HalfEdgeId t1_VC = new(t1Base + 0); // gegenüber a: v->c
        HalfEdgeId t1_CA = new(t1Base + 1); // gegenüber v: c->a (aussen, war eCA)
        HalfEdgeId t1_AV = new(t1Base + 2); // gegenüber c: a->v

        HalfEdgeId t2_VD = new(t2Base + 0); // gegenüber b: v->d
        HalfEdgeId t2_DB = new(t2Base + 1); // gegenüber v: d->b (aussen, war eDB)
        HalfEdgeId t2_BV = new(t2Base + 2); // gegenüber d: b->v

        HalfEdgeId t3_BC = t3Base;              // gegenüber v: b->c (aussen, war eBC)
        HalfEdgeId t3_CV = t3Base.WithCorner(1); // gegenüber b: c->v
        HalfEdgeId t3_VB = t3Base.WithCorner(2); // gegenüber c: v->b

        HalfEdgeId t4_AD = t4Base;              // gegenüber v: a->d (aussen, war eAD)
        HalfEdgeId t4_DV = t4Base.WithCorner(1); // gegenüber a: d->v
        HalfEdgeId t4_VA = t4Base.WithCorner(2); // gegenüber d: v->a

        SetTwin(t1_CA, twinCA);
        SetTwin(t3_BC, twinBC);
        SetTwin(t4_AD, twinAD);
        SetTwin(t2_DB, twinDB);

        SetTwin(t1_VC, t3_CV); // neue Diagonale v-c
        SetTwin(t1_AV, t4_VA); // neue Teilkante a-v (aus dem gesplitteten a->b)
        SetTwin(t2_BV, t3_VB); // neue Teilkante b-v (aus dem gesplitteten a->b, andere Seite)
        SetTwin(t2_VD, t4_DV); // neue Diagonale v-d

        SetFixed(t1_CA, fixedCA);
        SetFixed(t3_BC, fixedBC);
        SetFixed(t4_AD, fixedAD);
        SetFixed(t2_DB, fixedDB);
        SetFixed(t1_VC, false); SetFixed(t3_CV, false);
        SetFixed(t2_VD, false); SetFixed(t4_DV, false);
        // a->b (fixedForward) wird zu a->v (t1_AV) + v->b (t3_VB); b->a (fixedBackward) zu v->a (t4_VA) + b->v (t2_BV).
        SetFixed(t1_AV, fixedForward);
        SetFixed(t3_VB, fixedForward);
        SetFixed(t4_VA, fixedBackward);
        SetFixed(t2_BV, fixedBackward);

        _vertexIncident[a] = t1_AV;
        _vertexIncident[v] = t1_VC;
        _vertexIncident[b] = t2_BV;
        _vertexIncident[c] = t1_CA;
        _vertexIncident[d] = t2_DB;

        EnqueueDelaunayCheck(t1_CA);
        EnqueueDelaunayCheck(t3_BC);
        EnqueueDelaunayCheck(t4_AD);
        EnqueueDelaunayCheck(t2_DB);

        EnforceDelaunay();
        return (t1_AV, t3_VB);
    }
}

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
    /// DCEL-Fallback (<see cref="Partition.InsertConstraintSegment"/>) zurückfallen.
    /// </summary>
    public bool TryConstrainSegment(int source, int target)
    {
        if (source == target) return true;

        var src = _points[source];
        var tgt = _points[target];

        _transversalEdges.Clear();

        if (!GetTransversalsAndConstrainCollinear(src, tgt, source, target, out bool skippedConstraint))
            return false;

        if (_transversalEdges.Count > 0 && !TryClearSegmentPath(src, tgt))
            return false;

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

        return done;
    }

    /// <summary>
    /// Array-Portierung von <see cref="Partition.GetTransversalsAndConstrainCollinear"/>: läuft von
    /// <paramref name="source"/> in Richtung <paramref name="target"/>, folgt dabei bereits
    /// kollinear liegenden Kanten direkt (markiert sie sofort als Constraint), und sammelt für den
    /// restlichen Weg alle das Zielsegment kreuzenden Kanten als Vertex-Paare in
    /// <see cref="_transversalEdges"/> zur späteren Flip-Bereinigung durch
    /// <see cref="TryClearSegmentPath"/>.
    /// </summary>
    private bool GetTransversalsAndConstrainCollinear(
        Vector128<long> src, Vector128<long> tgt,
        int source, int target, out bool skippedConstraint)
    {
        skippedConstraint = false;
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
                _transversalEdges.Add((Origin(entrySide), Dest(entrySide)));
            else
                skippedConstraint = true;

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
}

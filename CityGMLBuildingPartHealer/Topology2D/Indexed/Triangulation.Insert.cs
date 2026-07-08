using CityGmlGeometry;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

public sealed partial class Triangulation
{
    private readonly BitSet _cavitySet = new();
    private readonly Queue<int> _cavityQueue = new(16);
    private readonly List<int> _cavityList = new(16);
    private readonly List<int> _boundaryEdgeList = new(16);
    private readonly Dictionary<int, int> _boundaryByOrigin = new(16);

    /// <summary>
    /// Fügt den Vertex <paramref name="v"/> per Bowyer-Watson ein: lokalisiert das (reale oder
    /// Ghost-)Dreieck, das ihn enthält (<see cref="Locate"/>), flutet von dort die Kavität aller
    /// Dreiecke, deren Umkreis <paramref name="v"/> enthält (<see cref="InCircle"/> — für
    /// Ghost-Dreiecke ein degenerierter Halbebenen-Test, siehe dort), und trianguliert die Kavität
    /// als Fächer von <paramref name="v"/> zu jeder Randkante neu. Da <see cref="InCircle"/> für
    /// Ghost-Dreiecke uniform mitspielt, deckt derselbe Code automatisch auch die Hüllerweiterung ab
    /// (neue Ghost-Dreiecke entstehen dabei implizit als normale Fächer-Dreiecke mit dem
    /// Ghost-Vertex als dritter Ecke) — kein Sonderfall wie in <see cref="Partition.InsertPoint"/>
    /// nötig. Vorbedingung: es existieren noch keine fixierten Kanten (Aufbau-Phase, vor jeder
    /// Constraint-Einfügung), daher ist keine Rücksicht auf <see cref="_fixedEdges"/> nötig.
    /// </summary>
    /// <returns>
    /// <c>false</c>, wenn <paramref name="v"/> exakt kollinear mit einer Randkante der Kavität liegt
    /// (ein Fächer-Dreieck hätte sonst Fläche 0) — bei ≤ 280 gerundeten Ganzzahl-Punkten kein rein
    /// theoretischer Fall (siehe <see cref="TryCreate"/>). In diesem Fall wird nichts mutiert (der
    /// Degenerationstest läuft, bevor irgendein Dreiecks-Slot überschrieben wird), der Aufrufer bricht
    /// den gesamten Aufbau ab.
    /// </returns>
    private bool InsertPoint(int v)
    {
        var p = _points[v];
        int startTri = Locate(p);

        _cavitySet.Clear();
        _cavityQueue.Clear();
        _cavityList.Clear();

        _cavitySet.Add(startTri);
        _cavityQueue.Enqueue(startTri);
        _cavityList.Add(startTri);

        while (_cavityQueue.Count > 0)
        {
            int t = _cavityQueue.Dequeue();
            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int e = baseE + c;
                int nt = TriangleOf(Twin(e));
                if (_cavitySet.Contains(nt)) continue;
                if (InCircle(nt, p))
                {
                    _cavitySet.Add(nt);
                    _cavityQueue.Enqueue(nt);
                    _cavityList.Add(nt);
                }
            }
        }

        _boundaryEdgeList.Clear();
        _boundaryByOrigin.Clear();
        foreach (int t in _cavityList)
        {
            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int e = baseE + c;
                int nt = TriangleOf(Twin(e));
                if (_cavitySet.Contains(nt)) continue;
                _boundaryEdgeList.Add(e);
                _boundaryByOrigin[Origin(e)] = e;
            }
        }

        int boundaryCount = _boundaryEdgeList.Count;
        Span<int> ring = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        int current = _boundaryEdgeList[0];
        for (int i = 0; i < boundaryCount; i++)
        {
            ring[i] = current;
            int nextOrigin = Dest(current);
            if (!_boundaryByOrigin.TryGetValue(nextOrigin, out current))
            {
                throw new InvalidOperationException(
                    "InsertPoint: cavity boundary does not form a closed ring (corrupted topology).");
            }
        }
        if (current != _boundaryEdgeList[0])
        {
            throw new InvalidOperationException(
                $"InsertPoint: cavity boundary is not a single simple cycle (closed early into a sub-loop) — v={v} boundaryCount={boundaryCount}.");
        }

        // Randkanten-Endpunkte MÜSSEN vollständig gelesen werden, bevor irgendein Kavitäts-Slot
        // wiederverwendet (überschrieben) wird: mehrere Randkanten des Rings können demselben
        // ursprünglichen (gleich wiederzuverwendenden) Dreieck angehören (z. B. wenn die Kavität nur
        // aus einem einzigen Ghost-Dreieck besteht, dessen alle 3 Kanten Randkanten sind) — ein
        // interleaved Lesen/Schreiben würde dort bereits überschriebene Werte zurückliefern.
        Span<int> ringA = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        Span<int> ringB = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        Span<int> ringOuterTwin = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        for (int i = 0; i < boundaryCount; i++)
        {
            ringA[i] = Origin(ring[i]);
            ringB[i] = Dest(ring[i]);
            ringOuterTwin[i] = Twin(ring[i]);
        }

        // Entartungs-Check VOR jeder Mutation: liegt v exakt kollinear mit einer Randkante (a,b),
        // wäre das Fächer-Dreieck (a,b,v) eine Fläche-0-Entartung. Nichts wurde bislang überschrieben,
        // der Abbruch hier ist also sauber (kein Teilzustand).
        for (int i = 0; i < boundaryCount; i++)
        {
            int a = ringA[i], b = ringB[i];
            if (IsGhost(a) || IsGhost(b)) continue;
            if (DeterminantSign(_points[a], _points[b], p) <= 0) return false;
        }

        Span<int> newTriIds = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        int reuseIdx = 0;
        for (int i = 0; i < boundaryCount; i++)
        {
            int a = ringA[i];
            int b = ringB[i];
            int outerTwin = ringOuterTwin[i];

            int nt;
            if (reuseIdx < _cavityList.Count)
            {
                nt = _cavityList[reuseIdx++];
                int baseE = nt * 3;
                _triVerts[baseE] = a;
                _triVerts[baseE + 1] = b;
                _triVerts[baseE + 2] = v;
            }
            else
            {
                nt = NewTriangle(a, b, v);
            }
            newTriIds[i] = nt;

            SetTwin((nt * 3) + 0, outerTwin);
            if (!IsGhost(a)) _vertexIncident[a] = (nt * 3) + 0;
        }

        for (; reuseIdx < _cavityList.Count; reuseIdx++)
        {
            DeleteTriangle(_cavityList[reuseIdx]);
        }

        for (int i = 0; i < boundaryCount; i++)
        {
            int nt = newTriIds[i];
            int ntNext = newTriIds[(i + 1) % boundaryCount];
            SetTwin((nt * 3) + 1, (ntNext * 3) + 2);
        }

        _vertexIncident[v] = (newTriIds[0] * 3) + 2;

        // _lastTriangle muss ein REALES Dreieck bleiben: Locate() akzeptiert ein Ghost-Dreieck ohne
        // weitere Prüfung als Startpunkt der Kavitäts-Suche (siehe dort), was nur korrekt ist, wenn
        // es während des Walks tatsächlich über eine reale Kante erreicht wurde. Ein zufällig als
        // Ghost gecachtes _lastTriangle aus einer früheren, geometrisch unabhängigen Einfügung würde
        // sonst ungeprüft für den nächsten Punkt übernommen. Der Fächer enthält immer mindestens ein
        // reales Dreieck (die "reale Kante" des einzigen verbrauchten Ghost-Dreiecks im Minimalfall).
        for (int i = 0; i < boundaryCount; i++)
        {
            if (!IsGhostTriangle(newTriIds[i]))
            {
                _lastTriangle = newTriIds[i];
                break;
            }
        }

        return true;
    }

    /// <summary>
    /// Lokalisiert ein (reales oder Ghost-)Dreieck, dessen Umkreis-Test für <paramref name="p"/>
    /// garantiert erfüllt ist (Startpunkt für das Kavitäts-Wachstum in <see cref="InsertPoint"/>):
    /// läuft von <see cref="_lastTriangle"/> aus über reale Dreiecke, bis entweder alle drei Ecken
    /// nicht-negativ orientiert sind (p liegt in/auf diesem Dreieck) oder ein Ghost-Dreieck erreicht
    /// wird (sofort akzeptiert — für ein frisch betretenes Ghost-Dreieck ist der Halbebenen-Test aus
    /// <see cref="InCircle"/> per Konstruktion erfüllt). Bricht die Wanderung das Sicherheitslimit,
    /// greift ein linearer Fallback-Scan über alle lebenden Dreiecke (nur Robustheit bei entarteten/
    /// exakt-kollinearen Konfigurationen, kein Performance-Pfad).
    /// </summary>
    private int Locate(Vector128<long> p)
    {
        int t = _deletedTriangles.Contains(_lastTriangle) ? FindAnyLiveTriangle() : _lastTriangle;
        int guard = (TriangleCount * 2) + 16;
        while (guard-- > 0)
        {
            if (IsGhostTriangle(t)) return t;

            int baseE = t * 3;
            int a = _triVerts[baseE], b = _triVerts[baseE + 1], c = _triVerts[baseE + 2];

            if (DeterminantSign(_points[a], _points[b], p) < 0) { t = TriangleOf(Twin(baseE)); continue; }
            if (DeterminantSign(_points[b], _points[c], p) < 0) { t = TriangleOf(Twin(baseE + 1)); continue; }
            if (DeterminantSign(_points[c], _points[a], p) < 0) { t = TriangleOf(Twin(baseE + 2)); continue; }
            return t;
        }
        return BruteForceLocate(p);
    }

    private int FindAnyLiveTriangle()
    {
        int triCount = TriangleCount;
        for (int t = 0; t < triCount; t++)
        {
            if (!_deletedTriangles.Contains(t)) return t;
        }
        throw new InvalidOperationException("FindAnyLiveTriangle: no live triangle exists (empty mesh).");
    }

    private int BruteForceLocate(Vector128<long> p)
    {
        int triCount = TriangleCount;
        for (int t = 0; t < triCount; t++)
        {
            if (_deletedTriangles.Contains(t)) continue;
            int baseE = t * 3;
            int a = _triVerts[baseE], b = _triVerts[baseE + 1], c = _triVerts[baseE + 2];
            if (IsGhost(c))
            {
                if (DeterminantSign(_points[b], _points[a], p) < 0) return t;
            }
            else if (IsGhost(a))
            {
                if (DeterminantSign(_points[c], _points[b], p) < 0) return t;
            }
            else if (IsGhost(b))
            {
                if (DeterminantSign(_points[a], _points[c], p) < 0) return t;
            }
            else if (DeterminantSign(_points[a], _points[b], p) >= 0
                  && DeterminantSign(_points[b], _points[c], p) >= 0
                  && DeterminantSign(_points[c], _points[a], p) >= 0)
            {
                return t;
            }
        }

        throw new InvalidOperationException(
            "BruteForceLocate: no triangle (real or ghost) contains the point — corrupted topology.");
    }

    /// <summary>
    /// Umkreis-Test für die Kavitäts-Flutung: bei realen Dreiecken der exakte Delaunay-InCircle-Test
    /// (<see cref="MustFlipDelaunay"/>); bei Ghost-Dreiecken degeneriert der Umkreis eines Dreiecks
    /// durch zwei reale Punkte und den unendlich fernen Vertex zur Halbebene jenseits der realen
    /// Hüllkante — <paramref name="p"/> "ist im Umkreis", wenn es rechts dieser Kante liegt (also
    /// außerhalb der aktuellen Hülle). Das lässt Kavitäten bei hüllerweiternden Punkten automatisch
    /// die betroffenen Ghost-Dreiecke mit einschließen.
    /// </summary>
    private bool InCircle(int t, Vector128<long> p)
    {
        int baseE = t * 3;
        int a = _triVerts[baseE], b = _triVerts[baseE + 1], c = _triVerts[baseE + 2];

        if (IsGhost(c)) return DeterminantSign(_points[b], _points[a], p) < 0;
        if (IsGhost(a)) return DeterminantSign(_points[c], _points[b], p) < 0;
        if (IsGhost(b)) return DeterminantSign(_points[a], _points[c], p) < 0;

        return p.MustFlipDelaunay(_points[a], _points[b], _points[c]);
    }
}

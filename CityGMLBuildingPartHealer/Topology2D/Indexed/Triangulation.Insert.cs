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
    /// (ein Fächer-Dreieck hätte sonst Fläche 0). Die beiden häufigen Auslöser sind separat gelöst —
    /// Punkt exakt auf einer inneren Kante (Kanten-Split-Vorpfad, s. u.) bzw. exakt auf einer
    /// Hüllkante (Ghost-Aufnahme in <see cref="HullEdgeSeesPoint"/>) — sodass nur exotische
    /// Restfälle bleiben (z. B. Punkt exakt auf der Verlängerung einer Hüllkante, die zugleich
    /// Kavitätsrand ist). In diesem Fall wird nichts mutiert (der Degenerationstest läuft, bevor
    /// irgendein Dreiecks-Slot überschrieben wird), der Aufrufer bricht den gesamten Aufbau ab.
    /// </returns>
    private bool InsertPoint(int v)
    {
        var p = _points[v];
        int startTri = Locate(p, out int zeroEdge);

        // Vorpfad: liegt v exakt auf einer Kante des per Locate gefundenen Dreiecks (statt echt im
        // Inneren, Nullkante fällt als Nebenprodukt des Walks ab), wäre ein Fächer-Dreieck gegen
        // diese Kante entartet (Fläche 0) -- der bestehende Kavitäts-Flood unten würde das über
        // seinen Entartungs-Check weiter unten erst nach vollem Kavitäts-Wachstum erkennen und
        // ergebnislos abbrechen. Stattdessen direkt die Kante splitten (Array-Äquivalent zu
        // Partition.InsertPoints Fallunterscheidung SplitTriangle vs. SplitHalfedge). Nur für den
        // Fall, dass beide Nachbardreiecke der Kante real sind -- liegt v exakt auf der aktuellen
        // Hüllkante (Nachbarseite ist ein Ghost-Dreieck), übernimmt der Kavitäts-Pfad: dessen
        // Ghost-Halbebenen-Test nimmt das Ghost-Dreieck dann mit in die Kavität auf
        // (<see cref="HullEdgeSeesPoint"/>), wodurch die Hülle implizit um v erweitert wird.
        if (zeroEdge >= 0 && !IsGhostTriangle(TriangleOf(Twin(zeroEdge))))
        {
#if DEBUG
            InsertDiagnostics.EdgeSplitPrePathTaken++;
#endif
            SplitEdgeAtVertex(zeroEdge, v);
            return true;
        }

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
            int cavityDetSign = DeterminantSign(_points[a], _points[b], p);
            if (cavityDetSign <= 0)
            {
#if DEBUG
                if (cavityDetSign == 0)
                {
                    InsertDiagnostics.CavityDegenerateCollinear++;
                    if (IsGhostTriangle(TriangleOf(ringOuterTwin[i]))) InsertDiagnostics.CavityDegenerateCollinearHull++;
                }
                else InsertDiagnostics.CavityDegenerateWrongSide++;
#endif
                return false;
            }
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
    /// <see cref="InCircle"/> per Konstruktion erfüllt). Die Eintrittskante des jeweils aktuellen
    /// Dreiecks wird nicht erneut getestet: ihr Vorzeichen ist strikt positiv, weil der Wechsel nur
    /// bei strikt negativem Vorzeichen auf der Gegenseite stattfand — dadurch kostet jeder Schritt
    /// nach dem ersten nur zwei statt drei Determinanten. Bricht die Wanderung das Sicherheitslimit,
    /// greift ein linearer Fallback-Scan über alle lebenden Dreiecke (nur Robustheit bei entarteten/
    /// exakt-kollinearen Konfigurationen, kein Performance-Pfad).
    /// </summary>
    /// <param name="zeroEdge">
    /// Endet der Walk in einem realen Dreieck und liegt <paramref name="p"/> dabei exakt auf einer
    /// seiner Kanten (Determinante 0), die globale Kanten-ID dieser Kante, sonst -1. Fällt als
    /// Nebenprodukt der ohnehin berechneten Vorzeichen ab (die Eintrittskante kann nie die Nullkante
    /// sein, s. o.); mehr als eine Nullkante hieße p == gemeinsamer Eckpunkt, was die vorgelagerte
    /// Deduplizierung ausschließt. Bei einem Ghost-Ergebnis immer -1.
    /// </param>
    private int Locate(Vector128<long> p, out int zeroEdge)
    {
        int t = _deletedTriangles.Contains(_lastTriangle) ? FindAnyLiveTriangle() : _lastTriangle;
        int entry = -1;
        int guard = (TriangleCount * 2) + 16;
        while (guard-- > 0)
        {
            if (IsGhostTriangle(t))
            {
                zeroEdge = -1;
                return t;
            }

            int baseE = t * 3;
            int a = _triVerts[baseE], b = _triVerts[baseE + 1], c = _triVerts[baseE + 2];
            int zero = -1;

            if (entry != baseE)
            {
                int sign = DeterminantSign(_points[a], _points[b], p);
                if (sign < 0) { entry = Twin(baseE); t = TriangleOf(entry); continue; }
                if (sign == 0) zero = baseE;
            }
            if (entry != baseE + 1)
            {
                int sign = DeterminantSign(_points[b], _points[c], p);
                if (sign < 0) { entry = Twin(baseE + 1); t = TriangleOf(entry); continue; }
                if (sign == 0) zero = baseE + 1;
            }
            if (entry != baseE + 2)
            {
                int sign = DeterminantSign(_points[c], _points[a], p);
                if (sign < 0) { entry = Twin(baseE + 2); t = TriangleOf(entry); continue; }
                if (sign == 0) zero = baseE + 2;
            }

            zeroEdge = zero;
            return t;
        }
        return BruteForceLocate(p, out zeroEdge);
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

    private int BruteForceLocate(Vector128<long> p, out int zeroEdge)
    {
        zeroEdge = -1;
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
            else
            {
                int signAb = DeterminantSign(_points[a], _points[b], p);
                if (signAb < 0) continue;
                int signBc = DeterminantSign(_points[b], _points[c], p);
                if (signBc < 0) continue;
                int signCa = DeterminantSign(_points[c], _points[a], p);
                if (signCa < 0) continue;

                zeroEdge = signAb == 0 ? baseE : signBc == 0 ? baseE + 1 : signCa == 0 ? baseE + 2 : -1;
                return t;
            }
        }

        throw new InvalidOperationException(
            "BruteForceLocate: no triangle (real or ghost) contains the point — corrupted topology.");
    }

    /// <summary>
    /// Umkreis-Test für die Kavitäts-Flutung: bei realen Dreiecken der exakte Delaunay-InCircle-Test
    /// (<see cref="MustFlipDelaunay"/>); bei Ghost-Dreiecken degeneriert der Umkreis eines Dreiecks
    /// durch zwei reale Punkte und den unendlich fernen Vertex zur abgeschlossenen Halbebene jenseits
    /// der realen Hüllkante — <paramref name="p"/> "ist im Umkreis", wenn es rechts dieser Kante
    /// liegt (also außerhalb der aktuellen Hülle) oder exakt zwischen ihren Endpunkten auf ihr
    /// (<see cref="HullEdgeSeesPoint"/>). Das lässt Kavitäten bei hüllerweiternden Punkten
    /// automatisch die betroffenen Ghost-Dreiecke mit einschließen — auch im Grenzfall "Punkt exakt
    /// auf der Hüllkante", der sonst als kollineare Randkanten-Entartung den gesamten Aufbau
    /// abbrechen würde (siehe Entartungs-Check in <see cref="InsertPoint"/>).
    /// </summary>
    private bool InCircle(int t, Vector128<long> p)
    {
        int baseE = t * 3;
        int a = _triVerts[baseE], b = _triVerts[baseE + 1], c = _triVerts[baseE + 2];

        return IsGhost(c)
            ? HullEdgeSeesPoint(_points[b], _points[a], p)
            : IsGhost(a)
            ? HullEdgeSeesPoint(_points[c], _points[b], p)
            : IsGhost(b) ? HullEdgeSeesPoint(_points[a], _points[c], p) : p.MustFlipDelaunay(_points[a], _points[b], _points[c]);
    }

    /// <summary>
    /// Halbebenen-Test des Ghost-Zweigs von <see cref="InCircle"/>: <paramref name="p"/> liegt strikt
    /// jenseits der Hüllkante (x→y aus Ghost-Sicht, Determinante &lt; 0) — oder kollinear zu ihr und
    /// dabei zwischen den Endpunkten (Determinante 0 plus Bounding-Box, <see cref="IsPointOnSegment"/>).
    /// Der Zwischen-den-Endpunkten-Guard ist nötig, weil die Determinante auch auf der Verlängerung
    /// der Kante 0 ist — dort darf das Ghost-Dreieck nicht aufgenommen werden (p gehört zur Halbebene
    /// einer anderen Hüllkante, die es strikt sieht).
    /// </summary>
    private static bool HullEdgeSeesPoint(Vector128<long> x, Vector128<long> y, Vector128<long> p)
    {
        int sign = DeterminantSign(x, y, p);
        if (sign < 0) return true;
        if (sign != 0 || !IsPointOnSegment(x, y, p)) return false;
#if DEBUG
        InsertDiagnostics.GhostAbsorbedOnHullEdge++;
#endif
        return true;
    }

#if DEBUG
    /// <summary>Temporäre Batch-Diagnose: wie oft der neue Kanten-Split-Vorpfad in InsertPoint greift.</summary>
    public static class InsertDiagnostics
    {
        public static int EdgeSplitPrePathTaken;
        public static int GhostAbsorbedOnHullEdge;
        public static int CavityDegenerateCollinear;
        public static int CavityDegenerateCollinearHull;
        public static int CavityDegenerateWrongSide;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation.InsertPoint Diagnostics ===");
            Console.WriteLine($"  Kanten-Split-Vorpfad genutzt: {EdgeSplitPrePathTaken}");
            Console.WriteLine($"  Ghost-Dreieck wegen Punkt exakt auf Hüllkante aufgenommen: {GhostAbsorbedOnHullEdge}");
            Console.WriteLine($"  Kavitäts-Entartung: kollinear (vom Vorpfad NICHT abgedeckt): {CavityDegenerateCollinear}");
            Console.WriteLine($"  davon an Hüllkante (Ghost-Nachbar): {CavityDegenerateCollinearHull}");
            Console.WriteLine($"  Kavitäts-Entartung: falsche Seite (nie fixbar): {CavityDegenerateWrongSide}");
        }
    }
#endif
}

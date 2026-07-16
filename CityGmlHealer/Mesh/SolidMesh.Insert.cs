using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Grid;

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Unconstrained Bowyer-Watson-Einfügung, direkt auf den gemeinsamen globalen Arrays von
/// <see cref="SolidMesh"/> -- adaptiert aus der bewährten Vorgänger-Engine
/// (aus der früheren indexbasierten Triangulation), aber ohne den
/// dortigen Umweg über eine lokal indizierte Zwischenstruktur: Dreiecke werden von Anfang an mit
/// GLOBALEN Vertex-Indizes angelegt.
///
/// Scratch-Zustand (Kavitäts-Puffer, Vertex→Halbkante-Nachschlag, Rasterkoordinaten-Cache) lebt als
/// wiederverwendete Instanzfelder auf <see cref="SolidMesh"/> selbst, NICHT pro Fläche neu allokiert
/// -- eine echte Optimierung gegenüber dem Vorgänger (dort bekam jede Fläche ein frisches
/// <c>Triangulation</c>-Objekt mit eigenen Listen/Dictionaries): über alle Flächen eines Solids
/// hinweg wird derselbe Speicher wiederverwendet, <see cref="BeginInsertionSession"/> setzt ihn pro
/// Fläche nur zurück statt neu zu allokieren.
/// </summary>
public sealed partial class SolidMesh
{
    private readonly BitSet _cavitySet = new();
    private readonly Queue<int> _cavityQueue = new(16);
    private readonly List<int> _cavityList = new(16);
    private readonly List<int> _boundaryEdgeList = new(16);
    private readonly Dictionary<int, int> _boundaryByOrigin = new(16);
    private readonly Dictionary<int, int> _vertexIncident = new(16);
    private readonly Dictionary<int, Vector128<long>> _gridPointOf = new(16);
    private int _lastTriangle = -1;
    private int _sessionSurface = NoSurface;
    private Plane _sessionPlane;
    private FixedGrid _sessionGrid;

    /// <summary>Setzt den Einfüge-Scratch-Zustand für eine neue Fläche zurück (Wiederverwendung statt Neuallokation, siehe Typ-Doku). <paramref name="plane"/>/<paramref name="grid"/> werden nur für Steiner-Punkte (<see cref="SolidMesh.Constrain"/>) gebraucht, um einen neuen Rasterpunkt zurück nach 3D zu projizieren.</summary>
    internal void BeginInsertionSession(int surface, in Plane plane, in FixedGrid grid)
    {
        _vertexIncident.Clear();
        _gridPointOf.Clear();
        // Ein vorzeitiger Abbruch einer frueheren Sitzung (z. B. eine Exception mitten in
        // EnforceDelaunay) kann Eintraege in der Delaunay-Warteschlange zurücklassen. Deren
        // Halbkantenindizes sind dann Altlasten aus einer FRÜHEREN Sitzung -- nach mesh-weitem
        // Slot-Recycling (siehe AllocateTriangle-Doku) koennen sie in der NEUEN Sitzung auf
        // Vertices zeigen, die in der frisch geleerten _gridPointOf noch gar nicht registriert
        // sind (Nutzer-Fund: KeyNotFoundException in FlipSide ueber EnforceDelaunay).
        _delaunayQueue.Clear();
        _delaunayQueued.Clear();
        _lastTriangle = -1;
        _sessionSurface = surface;
        _sessionPlane = plane;
        _sessionGrid = grid;
    }

    /// <summary>Hinterlegt die für die aktuelle Einfüge-Sitzung gültige Rasterkoordinate eines globalen Vertex (flächen-eigene Projektion, siehe <see cref="Grid.FixedGrid"/>).</summary>
    internal void RegisterGridPoint(int globalVertex, Vector128<long> gridPoint) => _gridPointOf[globalVertex] = gridPoint;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vector128<long> GetSessionGridPoint(int globalVertex) => _gridPointOf[globalVertex];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetTwin(int halfEdge, int twin)
    {
        SetOpp(halfEdge, twin);
        SetOpp(twin, halfEdge);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RightOf(int halfEdge) => NextInTriangle(Twin(halfEdge));

    /// <summary>
    /// Legt das Startdreieck (v0,v1,v2 CCW) sowie die drei umgebenden Ghost-Dreiecke an, die
    /// gemeinsam den gesamten unbeschränkten Rand um das Startdreieck herum abdecken. Die drei
    /// Vertices müssen bereits nicht-kollinear und CCW-sortiert sein (Aufrufer, siehe
    /// <see cref="Healing.SurfaceIngest"/> für die Vorsortierung) und ihre Rasterkoordinate muss
    /// bereits über <see cref="RegisterGridPoint"/> hinterlegt sein.
    ///
    /// Herleitung (Ecke i = Kante GEGENÜBER Ecke i, siehe Typ-Doku von <see cref="SolidMesh"/>):
    /// t0.Ecke0 (gegenüber v0, verbindet v1-v2, Richtung v1->v2) muss mit g0 twinnen. Damit g0s
    /// eigene "gegenüber Ghost"-Kante (Ecke2, verbindet Ecke0-Ecke1) dieselbe Kante in
    /// GEGENGESETZTER Richtung (v2->v1) trägt, muss g0 = (v2,v1,Ghost) sein (Ecke0=v2,Ecke1=v1,
    /// Ecke2->Ecke0 = Ghost->v2... die Twin-Halbkante selbst braucht nur dieselben zwei Endpunkte,
    /// nicht zwingend Gegenrichtung). Analog fuer g1/g2. Die drei Ghost-Fächer-Verbindungen
    /// (Ecke0<->Ecke1 zwischen benachbarten Ghosts) ergeben sich aus dem gemeinsamen Ghost-Vertex.
    /// </summary>
    internal int BuildInitialTriangle(int v0, int v1, int v2)
    {
        int t0 = AllocateTriangle(v0, v1, v2, -1, -1, -1, _sessionSurface);
        int g0 = AllocateGhostTriangle(v2, v1, -1, -1, -1, _sessionSurface);
        int g1 = AllocateGhostTriangle(v0, v2, -1, -1, -1, _sessionSurface);
        int g2 = AllocateGhostTriangle(v1, v0, -1, -1, -1, _sessionSurface);

        SetTwin(t0 + 0, g0 + 2);
        SetTwin(t0 + 1, g1 + 2);
        SetTwin(t0 + 2, g2 + 2);

        // Ghost-Fan um den unendlichen Vertex.
        SetTwin(g0 + 0, g2 + 1);
        SetTwin(g0 + 1, g1 + 0);
        SetTwin(g1 + 1, g2 + 0);

        // Inzidente Halbkante je Vertex: Ecke k liegt am Ursprung von Halbkante (k+2)%3 (Origin =
        // Ecke (i+1)%3, aufgelöst nach i).
        _vertexIncident[v0] = t0 + 2;
        _vertexIncident[v1] = t0 + 0;
        _vertexIncident[v2] = t0 + 1;

        _lastTriangle = TriangleOf(t0);
        return t0;
    }

    /// <summary>
    /// Fügt den globalen Vertex <paramref name="v"/> (Rasterkoordinate bereits über
    /// <see cref="RegisterGridPoint"/> hinterlegt) per Bowyer-Watson ein: lokalisiert das Dreieck, das
    /// ihn enthält (<see cref="Locate"/>), flutet von dort die Kavität aller Dreiecke, deren Umkreis
    /// ihn enthält (<see cref="InCircle"/> -- degeneriert für Ghost-Dreiecke zu einem
    /// Halbebenen-Test, deckt Hüllerweiterung dadurch ohne Sonderfall ab), und trianguliert die
    /// Kavität als Fächer neu.
    /// </summary>
    /// <returns><c>false</c> nur bei einer geometrisch widersprüchlichen Kollision mit einem bereits
    /// vorhandenen Rastervertex oder bei einer degenerierten Kavitätsgrenze. Liegt der Punkt exakt
    /// im Inneren einer vorhandenen Kante, wird diese vor jeder Bowyer-Watson-Mutation lokal über den
    /// gemeinsamen <see cref="SplitEdgeAtVertex"/>-Pfad geteilt. Das gilt sowohl für eine innere
    /// Real/Real-Kante als auch für eine Real/Ghost-Hüllkante.</returns>
    internal bool InsertPoint(int v)
    {
        var p = _gridPointOf[v];
        int startTri = Locate(p, out int zeroEdge);

        // Locate ist bis hier rein lesend. Ein Punkt auf einer vorhandenen Kante darf nicht erst in
        // die Bowyer-Watson-Kavität gelangen: deren Fächer enthielte entlang dieser Kante mindestens
        // ein Dreieck mit Fläche 0. Beide Endpunkte sind real, weil Locate zeroEdge ausschließlich
        // aus einem realen Dreieck liefert. Die expliziten Prüfungen halten den Abbruch vollständig
        // transaktional, obwohl identische Rasterpunkte bereits in SurfaceIngest ausgeschlossen sind.
        if (zeroEdge >= 0)
        {
            int a = OriginVertex(zeroEdge);
            int b = DestVertex(zeroEdge);
            if (a == GhostVertex || b == GhostVertex || p == _gridPointOf[a] || p == _gridPointOf[b]
                || !IsPointOnSegment(_gridPointOf[a], _gridPointOf[b], p))
                return false;

            var (firstHalfEdge, _) = SplitEdgeAtVertex(zeroEdge, v);
            _lastTriangle = TriangleOf(firstHalfEdge);
#if DEBUG
            HealerDiagnostics.InsertionEdgeSplits++;
#endif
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
                _boundaryByOrigin[OriginVertex(e)] = e;
            }
        }

        int boundaryCount = _boundaryEdgeList.Count;
        Span<int> ring = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        int current = _boundaryEdgeList[0];
        for (int i = 0; i < boundaryCount; i++)
        {
            ring[i] = current;
            int nextOrigin = DestVertex(current);
            if (!_boundaryByOrigin.TryGetValue(nextOrigin, out current))
                throw new InvalidOperationException("InsertPoint: cavity boundary does not form a closed ring (corrupted topology).");
        }
        if (current != _boundaryEdgeList[0])
            throw new InvalidOperationException($"InsertPoint: cavity boundary is not a single simple cycle -- v={v} boundaryCount={boundaryCount}.");

        // Randkanten-Endpunkte MÜSSEN vollständig gelesen werden, bevor irgendein Kavitäts-Slot
        // wiederverwendet (überschrieben) wird -- mehrere Randkanten können demselben, gleich
        // wiederzuverwendenden Dreieck angehören.
        Span<int> ringA = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        Span<int> ringB = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        Span<int> ringOuterTwin = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        for (int i = 0; i < boundaryCount; i++)
        {
            ringA[i] = OriginVertex(ring[i]);
            ringB[i] = DestVertex(ring[i]);
            ringOuterTwin[i] = Twin(ring[i]);
        }

        // Entartungs-Check VOR jeder Mutation: nichts wurde bislang überschrieben, der Abbruch ist sauber.
        for (int i = 0; i < boundaryCount; i++)
        {
            int a = ringA[i], b = ringB[i];
            if (a == GhostVertex || b == GhostVertex) continue;
            if (DeterminantSign(_gridPointOf[a], _gridPointOf[b], p) <= 0)
                return false;
        }

        // Fächer-Dreieck aus Randkante (a,b) + Spitze v -- zwei Fälle statt drei (Nutzer-Original):
        // ist a Ghost, wird (b,v,Ghost) gebaut (Ghost dadurch an Ecke2); sonst (egal ob b Ghost ist
        // oder beide real) wird (v,a,b) gebaut -- landet b zufällig auf Ghost, sitzt er dort
        // automatisch schon an Ecke2, keine dritte Fallunterscheidung nötig. "outer" (alte Randkante,
        // bekommt outerTwin), "trailing" (b->v) und "leading" (v->a) sind je Fall fest:
        //   a=Ghost:  outer=Ecke1, trailing=Ecke2, leading=Ecke0
        //   sonst:    outer=Ecke0, trailing=Ecke1, leading=Ecke2
        Span<int> newTriBase = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        Span<int> trailingHalfEdge = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        Span<int> leadingHalfEdge = boundaryCount <= 256 ? stackalloc int[boundaryCount] : new int[boundaryCount];
        int reuseIdx = 0;
        for (int i = 0; i < boundaryCount; i++)
        {
            int a = ringA[i];
            int b = ringB[i];
            int outerTwin = ringOuterTwin[i];

            int va, vb, vc, outerCorner, trailingCorner, leadingCorner;
            if (a == GhostVertex)
            {
                va = b; vb = v; vc = GhostVertex;
                outerCorner = 1; trailingCorner = 2; leadingCorner = 0;
            }
            else
            {
                va = v; vb = a; vc = b;
                outerCorner = 0; trailingCorner = 1; leadingCorner = 2;
            }

            int ntBase;
            if (reuseIdx < _cavityList.Count)
            {
                int nt = _cavityList[reuseIdx++];
                int baseE = nt * 3;
                SetTriVerts(baseE, va, vb, vc);
                ntBase = baseE;
            }
            else
            {
                ntBase = AllocateTriangle(va, vb, vc, -1, -1, -1, _sessionSurface);
            }
            newTriBase[i] = ntBase;
            trailingHalfEdge[i] = ntBase + trailingCorner;
            leadingHalfEdge[i] = ntBase + leadingCorner;

            SetTwin(ntBase + outerCorner, outerTwin);
            if (a != GhostVertex) _vertexIncident[a] = ntBase + outerCorner;
        }

        for (; reuseIdx < _cavityList.Count; reuseIdx++)
            DeleteTriangle(_cavityList[reuseIdx]);

        for (int i = 0; i < boundaryCount; i++)
            SetTwin(trailingHalfEdge[i], leadingHalfEdge[(i + 1) % boundaryCount]);

        _vertexIncident[v] = leadingHalfEdge[0];

        // _lastTriangle muss ein REALES Dreieck bleiben (Locate akzeptiert ein Ghost-Dreieck ungeprüft
        // als Startpunkt -- korrekt nur, wenn es während des Walks tatsächlich erreicht wurde).
        for (int i = 0; i < boundaryCount; i++)
        {
            int t = TriangleOf(newTriBase[i]);
            if (!IsGhostTriangle(t))
            {
                _lastTriangle = t;
                break;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetTriVerts(int baseE, int a, int b, int c)
    {
        _triVerts[baseE] = a;
        _triVerts[baseE + 1] = b;
        _triVerts[baseE + 2] = c;
    }

    /// <summary>
    /// Lokalisiert ein (reales oder Ghost-)Dreieck, dessen Umkreis-Test für <paramref name="p"/>
    /// garantiert erfüllt ist -- läuft von <see cref="_lastTriangle"/> aus über reale Dreiecke, bis
    /// entweder alle drei Ecken nicht-negativ orientiert sind oder ein Ghost-Dreieck erreicht wird
    /// (sofort akzeptiert). Auf einer echten Delaunay-Triangulation ist dieser orientierungsbasierte
    /// Walk nachweislich terminierend und zyklenfrei (leere-Umkreis-Eigenschaft garantiert Fortschritt
    /// Richtung Zielpunkt); da exakt in Ganzzahlen gerechnet wird, gibt es zusätzlich keine
    /// Gleitkomma-Wackel-Ties bei kollinearen Fällen. Das Sicherheitslimit ist daher reiner
    /// Bug-Schutz (korrupte Topologie durch einen Fehler an anderer Stelle) -- wird es überschritten,
    /// ist das ein echter Fehler, der auffallen soll, kein Fall für einen stillen Ausweich-Scan.
    /// </summary>
    private int Locate(Vector128<long> p, out int zeroEdge)
    {
        int t = _lastTriangle;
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

            // Kante a->b liegt GEGENÜBER Ecke2 (Ecke2 verbindet Ecke0-Ecke1), b->c gegenüber Ecke0,
            // c->a gegenüber Ecke1 -- siehe SolidMesh-Typ-Doku ("Ecke i" = Kante gegenüber Ecke i).
            if (entry != baseE + 2)
            {
                int sign = DeterminantSign(_gridPointOf[a], _gridPointOf[b], p);
                if (sign < 0) { entry = Twin(baseE + 2); t = TriangleOf(entry); continue; }
                if (sign == 0) zero = baseE + 2;
            }
            if (entry != baseE)
            {
                int sign = DeterminantSign(_gridPointOf[b], _gridPointOf[c], p);
                if (sign < 0) { entry = Twin(baseE); t = TriangleOf(entry); continue; }
                if (sign == 0) zero = baseE;
            }
            if (entry != baseE + 1)
            {
                int sign = DeterminantSign(_gridPointOf[c], _gridPointOf[a], p);
                if (sign < 0) { entry = Twin(baseE + 1); t = TriangleOf(entry); continue; }
                if (sign == 0) zero = baseE + 1;
            }

            zeroEdge = zero;
            return t;
        }

        throw new InvalidOperationException(
            "Locate: orientation walk exceeded its safety guard -- indicates corrupted topology (bug), not a valid degenerate input.");
    }

    /// <summary>
    /// Umkreis-Test für die Kavitäts-Flutung: bei realen Dreiecken der exakte Delaunay-InCircle-Test
    /// (<see cref="VectorExtensions.MustFlipDelaunay"/>); bei Ghost-Dreiecken (Ghost strikt an Ecke 2,
    /// siehe <see cref="GhostCorner"/>) degeneriert der Umkreis zur abgeschlossenen Halbebene jenseits
    /// der realen Hüllkante (<see cref="HullEdgeSeesPoint"/>), in der Richtung Ecke1->Ecke0.
    /// </summary>
    private bool InCircle(int t, Vector128<long> p)
    {
        int baseE = t * 3;
        int a = _triVerts[baseE], b = _triVerts[baseE + 1], c = _triVerts[baseE + 2];

        return c == GhostVertex
            ? HullEdgeSeesPoint(_gridPointOf[b], _gridPointOf[a], p)
            : p.MustFlipDelaunay(_gridPointOf[a], _gridPointOf[b], _gridPointOf[c]);
    }

    private bool HullEdgeSeesPoint(Vector128<long> x, Vector128<long> y, Vector128<long> p)
    {
        int sign = DeterminantSign(x, y, p);
        if (sign < 0) return true;
        return sign == 0 && IsPointOnSegment(x, y, p);
    }
}

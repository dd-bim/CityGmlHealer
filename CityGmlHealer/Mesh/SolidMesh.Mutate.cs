using CityGmlGeometry;

using CityGmlHealer.Grid;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Entfernt einzelne Vertices aus ihrer lokalen Stern-Nachbarschaft -- Umkehrung von
/// <see cref="InsertPoint"/>, für <see cref="Healing.CollinearCleanup"/>.
/// </summary>
public sealed partial class SolidMesh
{
    /// <summary>Findet eine reale fixierte Randkante eines Blocks ohne Sitzungs-/VertexIncident-Zustand.</summary>
    internal int FindFixedBoundaryEdge(SurfaceBlock block, int a, int b)
    {
        foreach (int triangle in block.TriangleIndices)
        {
            if (IsGhostTriangle(triangle)) continue;
            int baseEdge = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int edge = baseEdge + corner;
                if (!IsFixed(edge)) continue;
                int origin = OriginVertex(edge), destination = DestVertex(edge);
                if ((origin == a && destination == b) || (origin == b && destination == a))
                    return edge;
            }
        }
        return -1;
    }

    /// <summary>
    /// Prüft einen vorhandenen globalen Vertex als echten inneren Teilpunkt einer Real↔Ghost-
    /// Randkante. Die beiden neuen realen Dreiecke müssen im Integer-Gitter strikt positiv bleiben.
    /// Diese Methode ist rein lesend und dient der Batch-Vorvalidierung im HoleClosing.
    /// </summary>
    internal bool CanSplitBoundaryEdge(in Precision precision, int edge, int vertex)
        => TryGetBoundarySplitData(in precision, edge, vertex, out _, out _, out _, out _, out _, out _);

    /// <summary>
    /// Spaltet eine validierte Randkante lokal. Aus einem Real-/Ghost-Paar entstehen zwei reale und
    /// zwei Ghost-Dreiecke; anschließend wird nur die betroffene Nachbarschaft nach-Delaunayisiert.
    /// </summary>
    internal bool TrySplitBoundaryEdge(
        in Precision precision, int edge, int vertex, out int firstHalfEdge, out int secondHalfEdge)
    {
        firstHalfEdge = secondHalfEdge = -1;
        if (!TryGetBoundarySplitData(in precision, edge, vertex,
            out var block, out var grid, out _, out _, out _, out var gv))
            return false;

        int a = OriginVertex(edge);
        var allStarts = CaptureBoundaryStarts(block.BoundaryRingStarts, edge, a, vertex);
        var exteriorStarts = CaptureBoundaryStarts(block.ExteriorBoundaryRingStarts, edge, a, vertex);
        var interiorStarts = CaptureBoundaryStarts(block.InteriorBoundaryRingStarts, edge, a, vertex);

        BeginInsertionSession(block.Index, block.Plane, grid);
        var registered = new BitSet(VertexCount);
        foreach (int triangle in block.TriangleIndices)
        {
            int baseVertex = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int current = _triVerts[baseVertex + corner];
                if (current == GhostVertex || !registered.Add(current)) continue;
                RegisterGridPoint(current, grid.ToGrid(
                    block.Plane.ProjectToLocal(GetSurfacePoint(block, current))));
            }
        }
        RegisterGridPoint(vertex, gv);

        (firstHalfEdge, secondHalfEdge) = SplitEdgeAtVertex(edge, vertex);
        RestoreBoundaryStarts(block, block.BoundaryRingStarts, allStarts);
        RestoreBoundaryStarts(block, block.ExteriorBoundaryRingStarts, exteriorStarts);
        RestoreBoundaryStarts(block, block.InteriorBoundaryRingStarts, interiorStarts);
        block.FullyStitched = false;
        return true;
    }

    private bool TryGetBoundarySplitData(
        in Precision precision,
        int edge,
        int vertex,
        out SurfaceBlock block,
        out FixedGrid grid,
        out Vector128<long> ga,
        out Vector128<long> gb,
        out Vector128<long> gc,
        out Vector128<long> gv)
    {
        block = null!;
        grid = default;
        ga = gb = gc = gv = default;
        if (edge < 0 || edge >= _triVerts.Count || vertex < 0 || vertex >= VertexCount
            || !IsFixed(edge) || IsGhostTriangle(TriangleOf(edge))
            || !IsGhostTriangle(TriangleOf(Twin(edge))))
            return false;

        int owner = _triSurface[TriangleOf(edge)];
        if (owner < 0 || owner >= Blocks.Count)
            return false;
        block = Blocks[owner];

        int a = OriginVertex(edge), b = DestVertex(edge), c = _triVerts[edge];
        if (vertex == a || vertex == b || vertex == c)
            return false;
        foreach (int triangle in block.TriangleIndices)
        {
            int baseVertex = triangle * 3;
            if (_triVerts[baseVertex] == vertex || _triVerts[baseVertex + 1] == vertex
                || _triVerts[baseVertex + 2] == vertex)
                return false;
        }

        var pa = block.Plane.ProjectToLocal(GetSurfacePoint(block, a));
        var pb = block.Plane.ProjectToLocal(GetSurfacePoint(block, b));
        var pc = block.Plane.ProjectToLocal(GetSurfacePoint(block, c));
        var pv = block.Plane.ProjectToLocal(GetSearchPoint(vertex));
        var ab = pb - pa;
        double lengthSquared = Vector128.Dot(ab, ab);
        if (!(lengthSquared > 1e-20))
            return false;
        double t = Vector128.Dot(pv - pa, ab) / lengthSquared;
        if (!(t > 1e-10 && t < 1.0 - 1e-10))
            return false;
        var difference = pv - (pa + (ab * t));
        if (Vector128.Dot(difference, difference) > precision.PointThresholdSquared)
            return false;

        var min = Vector128.Min(Vector128.Min(pa, pb), Vector128.Min(pc, pv));
        var max = Vector128.Max(Vector128.Max(pa, pb), Vector128.Max(pc, pv));
        foreach (int triangle in block.TriangleIndices)
        {
            int baseVertex = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int current = _triVerts[baseVertex + corner];
                if (current == GhostVertex) continue;
                var point = block.Plane.ProjectToLocal(GetSurfacePoint(block, current));
                min = Vector128.Min(min, point);
                max = Vector128.Max(max, point);
            }
        }
        if (!FixedGrid.TryDetermine(in precision, min, max, out grid))
            return false;
        ga = grid.ToGrid(pa); gb = grid.ToGrid(pb); gc = grid.ToGrid(pc); gv = grid.ToGrid(pv);
        return VectorExtensions.DeterminantSign(ga, gv, gc) > 0
            && VectorExtensions.DeterminantSign(gv, gb, gc) > 0;
    }

    private (int a, int b)[] CaptureBoundaryStarts(List<int> starts, int splitEdge, int a, int vertex)
    {
        var pairs = new (int a, int b)[starts.Count];
        for (int i = 0; i < starts.Count; i++)
            pairs[i] = starts[i] == splitEdge
                ? (a, vertex)
                : (OriginVertex(starts[i]), DestVertex(starts[i]));
        return pairs;
    }

    private void RestoreBoundaryStarts(SurfaceBlock block, List<int> starts, (int a, int b)[] pairs)
    {
        for (int i = 0; i < pairs.Length; i++)
        {
            int edge = FindFixedBoundaryEdge(block, pairs[i].a, pairs[i].b);
            if (edge < 0)
                throw new InvalidOperationException(
                    $"Boundary start {pairs[i].a}-{pairs[i].b} disappeared during a validated edge split.");
            starts[i] = edge;
        }
    }

    /// <summary>
    /// Entfernt <paramref name="v"/>, dessen einzige zwei fixierte Kanten
    /// <paramref name="fixedHalfEdgeA"/>/<paramref name="fixedHalfEdgeB"/> (beide mit Origin = <paramref name="v"/>)
    /// sind. Kernidee: <paramref name="v"/>s Grad (Anzahl anliegender Dreiecke) wird per iterativem
    /// Kantenflippen (<see cref="FlipSide"/>, dieselbe Technik wie die klassische Delaunay-Vertex-
    /// Removal per Grad-Reduktion) so weit wie möglich reduziert -- <see cref="FlipSide"/> verweigert
    /// dabei GANZ VON SELBST jede Kante, die fixiert ist (schützt die beiden Zielkanten) oder an ein
    /// Ghost-Dreieck grenzt (schützt Loch-/Hüllenbereiche), eine gesonderte Fallunterscheidung nach
    /// Bogen-Art ist deshalb NICHT nötig. Zwei Endzustände werden akzeptiert:
    /// <list type="bullet">
    /// <item>Grad 2 (beide Seiten waren real): die beiden verbliebenen (Spiegel-)Dreiecke werden
    /// gelöscht, ihre jeweils "äußeren" (nicht an v grenzenden) Kanten direkt miteinander verbunden.</item>
    /// <item>Grad 3 mit genau einer realen und zwei Ghost-Speichen (die Ghost-Speichen teilen sich eine
    /// gemeinsame v-Ghost-Kante -- der lokal konvexe Regelfall an der echten Hülle): alle drei Dreiecke
    /// werden durch EIN neues Ghost-Dreieck ersetzt.</item>
    /// </list>
    /// Jede andere Endstruktur (z. B. ein reflexer Ghost-Bogen mit mehr als zwei Dreiecken, oder ein
    /// Bogen, in dem sich reale und Ghost-Dreiecke abwechseln und den Flip-Fortschritt vorzeitig
    /// blockieren) führt zu einem sauberen <c>false</c> statt einer riskanten Improvisation --
    /// <paramref name="v"/> bleibt dann unverändert stehen.
    /// </summary>
    internal bool TryRemoveVertex(in Precision precision, int v, int fixedHalfEdgeA, int fixedHalfEdgeB)
    {
        if (OriginVertex(fixedHalfEdgeA) != v || OriginVertex(fixedHalfEdgeB) != v)
            return false;

        int ownerSurface = _triSurface[TriangleOf(fixedHalfEdgeA)];
        if (ownerSurface == NoSurface || ownerSurface != _triSurface[TriangleOf(fixedHalfEdgeB)])
            return false;

        int neighborA = DestVertex(fixedHalfEdgeA);
        int neighborB = DestVertex(fixedHalfEdgeB);
        if (neighborA == GhostVertex || neighborB == GhostVertex || neighborA == neighborB)
            return false;

        // 1. Vollen Stern (real + Ghost) ab fixedHalfEdgeA einsammeln: bestätigt, dass fixedHalfEdgeB
        // überhaupt in derselben lokalen Insel liegt (siehe SolidMesh-Typ-Doku -- nach einem Merge
        // können zwei fixierte Kanten desselben Vertex zu UNTERSCHIEDLICHEN, nie per Twin verbundenen
        // Inseln gehören; die Rotation kehrt dann nie über fixedHalfEdgeB), und liefert den realen
        // Punktumfang für die Gitter-Registrierung.
        var initialSpokes = new List<int>(8) { fixedHalfEdgeA };
        int cur = fixedHalfEdgeA;
        bool foundB = false;
        int guard = (TriangleCount * 3) + 16;
        while (guard-- > 0)
        {
            cur = RightOf(cur);
            if (cur == fixedHalfEdgeA)
                break;
            if (OriginVertex(cur) != v)
                return false;
            if (cur == fixedHalfEdgeB)
                foundB = true;
            initialSpokes.Add(cur);
        }
        if (!foundB)
            return false;

        // 2. Gitter-Koordinaten für v + alle realen Nachbarn frisch registrieren -- der Einfüge-
        // Sitzungszustand (siehe SolidMesh.Insert.cs) wurde für diese Fläche längst zurückgesetzt.
        var block = Blocks[ownerSurface];
        var realVertices = new List<int>(initialSpokes.Count + 1) { v };
        foreach (int he in initialSpokes)
        {
            int dest = DestVertex(he);
            if (dest != GhostVertex && !realVertices.Contains(dest))
                realVertices.Add(dest);
        }

        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        var local2d = new Vector128<double>[realVertices.Count];
        for (int i = 0; i < realVertices.Count; i++)
        {
            var p = block.Plane.ProjectToLocal(GetSurfacePoint(block, realVertices[i]));
            local2d[i] = p;
            min = Vector128.Min(min, p);
            max = Vector128.Max(max, p);
        }
        if (!FixedGrid.TryDetermine(in precision, min, max, out var grid))
        {
#if DEBUG
            HealerDiagnostics.CollinearFail_GridFailed++;
#endif
            return false;
        }
        for (int i = 0; i < realVertices.Count; i++)
            RegisterGridPoint(realVertices[i], grid.ToGrid(local2d[i]));

        // 3. Grad von v so lange reduzieren, bis FlipSide keinen Fortschritt mehr findet -- siehe
        // Typ-Doku, warum keine Bogen-Fallunterscheidung nötig ist. _vertexIncident[v] wird von
        // FlipSide bei jedem Flip, der v betrifft, automatisch aktuell gehalten (v ist immer einer der
        // vier beteiligten Eckpunkte, da nur von v ausgehende Speichen geflippt werden) -- als
        // selbstaktualisierender Dreh-Anker robuster als ein einzelner, potenziell durch einen Flip
        // überschriebener Halbkantenindex.
        _vertexIncident[v] = fixedHalfEdgeA;
        var touchedTriangles = new HashSet<int>();
        int flipGuard = initialSpokes.Count + 4;
        while (flipGuard-- > 0)
        {
            int start = _vertexIncident[v];
            var rot = new List<int>(8) { start };
            int rc = start;
            while (true)
            {
                rc = RightOf(rc);
                if (rc == start)
                    break;
                rot.Add(rc);
            }
            if (rot.Count <= 2)
                break; // Zielgrad erreicht (2 reale Speichen) -- fertig kollabiert.

            bool flipped = false;
            foreach (int he in rot)
            {
                int t1 = TriangleOf(he);
                int t2 = TriangleOf(Twin(he));
                if (FlipSide(he, delaunay: false, out _))
                {
                    touchedTriangles.Add(t1);
                    touchedTriangles.Add(t2);
                    flipped = true;
                    break;
                }
            }
            if (!flipped)
                break; // kein Fortschritt mehr moeglich -- Endzustand unten pruefen (Grad 3 mit 1 real+2 Ghost, oder Fehlschlag).
        }

        // 4. Endzustand einsammeln und klassifizieren.
        int anchor = _vertexIncident[v];
        var finalSpokes = new List<int>(4) { anchor };
        int fc = anchor;
        int finalGuard = 8;
        while (finalGuard-- > 0)
        {
            fc = RightOf(fc);
            if (fc == anchor)
                break;
            finalSpokes.Add(fc);
        }

        bool removed;
        if (finalSpokes.Count == 2)
            removed = TryFinishBothReal(finalSpokes, neighborA, neighborB, ownerSurface, touchedTriangles);
        else if (finalSpokes.Count == 3)
            removed = TryFinishOneGhostPair(finalSpokes, neighborA, neighborB, ownerSurface, touchedTriangles);
        else
            removed = false;

        if (!removed)
        {
#if DEBUG
            HealerDiagnostics.CollinearFail_FlipFailed++;
#endif
            return false;
        }

        // 5. Randring-Startkanten des Blocks reparieren, falls sie auf einen der (Flip-überschriebenen
        // oder gelöschten) Dreiecks-Slots verwiesen haben.
        RepairBoundaryStarts(block.BoundaryRingStarts, touchedTriangles);
        RepairBoundaryStarts(block.ExteriorBoundaryRingStarts, touchedTriangles);
        RepairBoundaryStarts(block.InteriorBoundaryRingStarts, touchedTriangles);

        return true;
    }

    private void RepairBoundaryStarts(List<int> starts, HashSet<int> touchedTriangles)
    {
        for (int i = 0; i < starts.Count; i++)
        {
            if (touchedTriangles.Contains(TriangleOf(starts[i])) && _lastRemovalSurvivor >= 0)
                starts[i] = _lastRemovalSurvivor;
        }
    }

    // Vom jeweiligen TryFinish...-Pfad gesetzt: eine garantiert überlebende, fixierte Halbkante auf dem
    // reparierten Rand -- Ersatzwert für veraltete BoundaryRingStarts-Einträge (siehe Schritt 5).
    private int _lastRemovalSurvivor;

    /// <summary>Grad-2-Endzustand: beide verbliebenen (Spiegel-)Dreiecke sind real -- direkt verbinden, kein neues Dreieck nötig.</summary>
    private bool TryFinishBothReal(List<int> finalSpokes, int neighborA, int neighborB, int ownerSurface, HashSet<int> touchedTriangles)
    {
        int he1 = finalSpokes[0], he2 = finalSpokes[1];
        if (IsGhostTriangle(TriangleOf(he1)) || IsGhostTriangle(TriangleOf(he2)))
            return false;

        int d1 = DestVertex(he1), d2 = DestVertex(he2);
        bool matches = (d1 == neighborA && d2 == neighborB) || (d1 == neighborB && d2 == neighborA);
        if (!matches)
            return false;

        int opp1 = NextInTriangle(he1);
        int opp2 = NextInTriangle(he2);
        int outer1 = Twin(opp1);
        int outer2 = Twin(opp2);

        int t1 = TriangleOf(he1), t2 = TriangleOf(he2);
        if (TriangleOf(outer1) == t1 || TriangleOf(outer1) == t2 || TriangleOf(outer2) == t1 || TriangleOf(outer2) == t2)
            return false; // entartet (Block zu klein) -- unveraendert lassen.

        touchedTriangles.Add(t1);
        touchedTriangles.Add(t2);

        DeleteTriangle(t1);
        DeleteTriangle(t2);

        SetTwin(outer1, outer2);
        // NUR EINE Richtung fixieren (siehe SolidMesh.Constrain.cs-Konvention/FindFixedEdge-Doku) --
        // beide zu fixieren gibt dem Zielvertex zwei "ausgehende" Fixed-Kanten mit identischem
        // Gegenpaar, was Stitching.TryCollectFixedRing's Origin-Weiterlauf (nimmt blind die erste
        // Kante mit passendem Origin) je nach Listenreihenfolge rückwärts statt vorwärts laufen lassen
        // kann.
        SetFixed(outer1, true);

        _lastRemovalSurvivor = outer1;
        return true;
    }

    /// <summary>Grad-3-Endzustand: eine reale Speiche + ein Ghost-Paar (gemeinsame v-Ghost-Kante) -- alle drei Dreiecke durch ein neues Ghost-Dreieck ersetzen.</summary>
    private bool TryFinishOneGhostPair(List<int> finalSpokes, int neighborA, int neighborB, int ownerSurface, HashSet<int> touchedTriangles)
    {
        int realIdx = -1;
        for (int i = 0; i < 3; i++)
        {
            if (!IsGhostTriangle(TriangleOf(finalSpokes[i])))
            {
                if (realIdx >= 0)
                    return false; // mehr als eine reale Speiche -- keine gueltige 1-real+2-Ghost-Struktur.
                realIdx = i;
            }
        }
        if (realIdx < 0)
            return false;

        int heCollapsing = finalSpokes[realIdx];
        int heStable = finalSpokes[(realIdx + 1) % 3];
        int heMid = finalSpokes[(realIdx + 2) % 3];

        int collapsingNeighbor = DestVertex(heCollapsing);
        int stableNeighbor = collapsingNeighbor == neighborA ? neighborB : neighborA;
        if (collapsingNeighbor != neighborA && collapsingNeighbor != neighborB)
            return false;
        if (DestVertex(heStable) != stableNeighbor || DestVertex(heMid) != GhostVertex)
            return false;

        int oppStable = NextInTriangle(heStable);       // stableNeighbor -> Ghost
        int oppMid = NextInTriangle(heMid);              // Ghost -> collapsingNeighbor
        int oppCollapsing = NextInTriangle(heCollapsing); // collapsingNeighbor -> stableNeighbor (wird zur neuen fixierten Kante)

        int outerGhost1 = Twin(oppStable);
        int outerGhost2 = Twin(oppMid);
        int outerZ = Twin(oppCollapsing);

        if (IsGhostTriangle(TriangleOf(outerZ)))
            return false; // Block haette danach keine reale Innenflaeche mehr -- Block zu klein/degeneriert.

        int t0 = TriangleOf(heStable), t1f = TriangleOf(heMid), t2f = TriangleOf(heCollapsing);
        touchedTriangles.Add(t0); touchedTriangles.Add(t1f); touchedTriangles.Add(t2f);

        DeleteTriangle(t0);
        DeleteTriangle(t1f);
        DeleteTriangle(t2f);

        int newGhostBase = AllocateGhostTriangle(collapsingNeighbor, stableNeighbor, outerGhost1, outerGhost2, outerZ, ownerSurface);
        SetOpp(outerGhost1, newGhostBase + 0);
        SetOpp(outerGhost2, newGhostBase + 1);
        SetOpp(outerZ, newGhostBase + 2);
        SetFixed(outerZ, true); // NUR EINE Richtung -- siehe Begruendung in TryFinishBothReal.

        _lastRemovalSurvivor = outerZ;
        return true;
    }
}

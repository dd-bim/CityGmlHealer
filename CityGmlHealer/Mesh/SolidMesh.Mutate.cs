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
    /// <item>Grad 2 (beide Seiten waren real, z. B. ein Punkt auf einem Lochrand tief im Flächeninneren
    /// -- Ghost markiert in dieser Codebasis NUR die echte Punktmengen-Hülle, NICHT jeden Ringrand,
    /// siehe <see cref="SolidMesh"/>-Typ-Doku): die beiden verbliebenen (Spiegel-)Dreiecke werden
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
        for (int i = 0; i < block.BoundaryRingStarts.Count; i++)
        {
            if (touchedTriangles.Contains(TriangleOf(block.BoundaryRingStarts[i])) && _lastRemovalSurvivor >= 0)
                block.BoundaryRingStarts[i] = _lastRemovalSurvivor;
        }

        return true;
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

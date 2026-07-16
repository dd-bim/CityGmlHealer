using CityGmlElements.Elements;
using CityGmlGeometry;

using CityGmlHealer.Mesh;

using System.Linq;
using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 3: EIN globaler Durchlauf, ERST wenn alle Flächen in <see cref="SolidMesh"/> eingefügt UND
/// constrained sind (siehe <see cref="SurfaceIngest"/>). Sammelt je Fläche alle Randringe über ihre
/// fixierten Kanten (<see cref="TryCollectFixedRing"/>), gruppiert sie solid-weit nach ungeordnetem
/// Vertex-Paar und bestimmt per BFS je Zusammenhangskomponente, verwurzelt an einer Ground-Fläche
/// (nie gespiegelt), welche Flächen relativ zu ihren Rohdaten gespiegelt sind
/// (<see cref="PropagateOrientation"/>) -- Stitching (wer grenzt an wen) und Orientierungspropagation
/// sind hier bewusst EIN Schritt, kein zweiter Cross-Check-Durchlauf.
///
/// Eine gespiegelte Fläche bekommt sowohl ihre Ebene (<c>Plane.Flipped()</c>) ALS AUCH die Windung
/// ALLER ihrer Dreiecke umgekehrt (<see cref="SolidMesh.FlipBlockWinding"/>, Nutzer-Vorgabe: ein
/// Dreieck ist IMMER CCW in seinem aktuellen 2D-System, ein Ebenen-Flip allein würde das verletzen).
/// Unkritisch an dieser Stelle, weil noch keine Cross-Block-Twin-Verknüpfung existiert.
///
/// Randkanten mit nur EINEM Eigentümer sind ein echtes Loch im Solid (an <see cref="HoleClosing"/>
/// delegiert). Kanten mit ≥3 Eigentümern werden erst nach einer vorläufigen Komponententrennung
/// ausgewertet: liefert jede unabhängig verbundene Shell genau zwei Eigentümer, bleiben die sich an
/// dieser Kante berührenden Solids getrennt; jede andere Aufteilung ist mehrdeutig und wird ohne
/// Änderung des Mesh abgelehnt.
///
/// Die gesamte Methode arbeitet transaktional: Paarungen, Komponenten, Flip-Paritäten und
/// FullyStitched-Status entstehen zunächst nur in Scratch-Arrays. Erst wenn ALLE Prüfungen erfolgreich
/// waren, werden Block-Metadaten und gegebenenfalls Winding/Plane gemeinsam aktualisiert.
/// </summary>
public static class Stitching
{
    internal readonly record struct StitchingFailure(string Reason, int Block = -1, int Edge = -1);
    private readonly record struct EdgeOwner(int Block, int HalfEdge);
    private readonly record struct SurfacePair(EdgeOwner First, EdgeOwner Second, bool SameDirection);

    /// <summary>
    /// <paramref name="openHalfEdges"/> sammelt alle Randkanten mit genau EINEM Eigentümer (echte
    /// Löcher im Solid) -- Rohmaterial für <see cref="HoleClosing"/>, das daraus geschlossene
    /// Randzyklen bildet (mehrere Flächen können gemeinsam den Rand EINES Lochs bilden).
    /// </summary>
    public static bool TryStitchAll(SolidMesh mesh, out List<int> openHalfEdges)
        => TryStitchAll(mesh, out openHalfEdges, out _);

    internal static bool TryStitchAll(
        SolidMesh mesh, out List<int> openHalfEdges, out StitchingFailure failure)
    {
        openHalfEdges = [];
        failure = default;
        int blockCount = mesh.Blocks.Count;
        if (blockCount == 0)
            return true;

        // 1. Pro Fläche jeden Ring über seine fixierten Kanten ablaufen.
        var ringsPerBlock = new List<int[]>[blockCount];
        for (int bi = 0; bi < blockCount; bi++)
        {
            var block = mesh.Blocks[bi];
            var rings = new List<int[]>(block.BoundaryRingStarts.Count);
            foreach (int start in block.BoundaryRingStarts)
            {
                if (!TryCollectFixedRing(mesh, block, start, out var ring))
                {
                    failure = new("fixed-ring-invalid", bi, start);
                    return false;
                }
                rings.Add(ring);
            }
            ringsPerBlock[bi] = rings;
        }

        // 2. Randkanten solid-weit nach ungeordnetem Vertex-Paar gruppieren.
        var owners = new Dictionary<(int, int), List<EdgeOwner>>();
        var seenBoundaryEdges = new BitSet(mesh.TriangleCount * 3);
        for (int bi = 0; bi < blockCount; bi++)
        {
            foreach (var ring in ringsPerBlock[bi])
            {
                foreach (int he in ring)
                {
                    if (seenBoundaryEdges.Contains(he))
                    {
                        failure = new("boundary-edge-repeated", bi, he);
                        return false;
                    }
                    seenBoundaryEdges.Set(he);
                    int a = mesh.OriginVertex(he), b = mesh.DestVertex(he);
                    var key = a < b ? (a, b) : (b, a);
                    if (!owners.TryGetValue(key, out var list))
                        owners[key] = list = [];
                    list.Add(new EdgeOwner(bi, he));
                }
            }
        }

        // 3. Zuerst nur zweifelsfreie Zweiergruppen paaren. Gruppen mit >=3 Eigentümern werden erst
        // nach dieser vorläufigen Komponententrennung betrachtet: bei zwei sich nur an einer Kante
        // berührenden Solids liegen dann idealerweise je zwei Eigentümer in jeder Komponente.
        var parent = new int[blockCount];
        var rank = new byte[blockCount];
        for (int i = 0; i < blockCount; i++) parent[i] = i;

        int Find(int value)
        {
            int root = value;
            while (parent[root] != root) root = parent[root];
            while (parent[value] != value)
            {
                int next = parent[value];
                parent[value] = root;
                value = next;
            }
            return root;
        }

        void Union(int first, int second)
        {
            int a = Find(first), b = Find(second);
            if (a == b) return;
            if (rank[a] < rank[b]) (a, b) = (b, a);
            parent[b] = a;
            if (rank[a] == rank[b]) rank[a]++;
        }

        var pairs = new List<SurfacePair>();
        var pairedHalfEdges = new BitSet(mesh.TriangleCount * 3);
        var ambiguousGroups = new List<List<EdgeOwner>>();
        foreach (var list in owners.Values)
        {
            if (list.Count == 1)
            {
                openHalfEdges.Add(list[0].HalfEdge);
                continue;
            }

            if (list.Count > 2)
            {
                ambiguousGroups.Add(list);
                continue;
            }

            if (list[0].Block == list[1].Block)
            {
                failure = new("same-block-edge-owners", list[0].Block, list[0].HalfEdge);
                return false;
            }

            // Koplanare Flächen, deren reale Dreiecke auf derselben Seite der gemeinsamen Kante
            // liegen, überdecken sich. Sie bleiben getrennt und sind keine Solid-Nachbarn.
            if (!CanPair(mesh, list[0], list[1]))
                continue;

            AddPair(mesh, list[0], list[1], pairs, pairedHalfEdges);
            Union(list[0].Block, list[1].Block);
        }

        foreach (var group in ambiguousGroups)
        {
            var byComponent = new Dictionary<int, List<EdgeOwner>>();
            foreach (var owner in group)
            {
                int component = Find(owner.Block);
                if (!byComponent.TryGetValue(component, out var componentOwners))
                    byComponent[component] = componentOwners = [];
                componentOwners.Add(owner);
            }

            foreach (var componentOwners in byComponent.Values)
            {
                // Eine mehrdeutige geometrische Kante ist nur dann sicher auflösbar, wenn jede
                // bereits unabhängig ermittelte Shell exakt zwei eigene Randflächen beisteuert.
                if (componentOwners.Count != 2
                    || componentOwners[0].Block == componentOwners[1].Block
                    || !CanPair(mesh, componentOwners[0], componentOwners[1]))
                {
                    failure = new("ambiguous-edge-owners", componentOwners[0].Block,
                        componentOwners[0].HalfEdge);
                    return false;
                }
                AddPair(mesh, componentOwners[0], componentOwners[1], pairs, pairedHalfEdges);
            }
        }

        var adjacency = new List<(int neighbor, bool sameDirection)>[blockCount];
        for (int i = 0; i < blockCount; i++) adjacency[i] = [];
        foreach (var pair in pairs)
        {
            adjacency[pair.First.Block].Add((pair.Second.Block, pair.SameDirection));
            adjacency[pair.Second.Block].Add((pair.First.Block, pair.SameDirection));
        }

        // 4. BFS je validierter Zusammenhangskomponente. Mehrfachkanten verbinden ausschließlich
        // Eigentümer innerhalb derselben vorläufigen Shell und niemals zwei berührende Solids.
        // Wurzel-Wahl
        // in drei Staffeln, je die sicherste zuerst:
        //   a) Ground -- Normale konstruktionsbedingt immer nach unten/aussen, nie spiegelbar.
        //   b) Roof mit eindeutig nach oben zeigender Normale (Nutzer-Vorgabe: genauso sicher
        //      unflip-bar wie Ground -- eine Komponente OHNE Ground, aber MIT Dach, ist normal, z. B.
        //      ein Anbau, dessen Bodenflaeche gar nicht separat modelliert ist).
        //   c) Beliebiger erster unbesuchter Block als Notbremse -- ein Solid nur aus Waenden ist
        //      topologisch unmoeglich (kein Boden/Dach zum Schliessen), kommt also praktisch nicht vor;
        //      falls doch, ist dessen Ausgangsorientierung nicht verifizierbar und bleibt unveraendert
        //      (Rohdaten-Konvention: Aussenflaechen zeigen bereits nach aussen).
        var visited = new bool[blockCount];
        var flip = new bool[blockCount];
        var componentOf = new int[blockCount];
        Array.Fill(componentOf, -1);
        int componentId = 0;
        var componentMembers = new List<int>();

        // Zuerst ausschließlich Ground-Komponenten verankern. Eine kombinierte Schleife würde bei
        // kleinerem Blockindex versehentlich ein Roof wählen, obwohl dieselbe Shell einen eindeutig
        // nach unten orientierten Ground besitzt.
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi] || mesh.Blocks[bi].SurfaceType != SurfaceType.Ground)
                continue;
            componentMembers.Clear();
            if (!PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers))
            {
                failure = new("orientation-conflict", bi);
                return false;
            }
            foreach (int m in componentMembers)
                componentOf[m] = componentId;
            componentId++;
        }
        // Komponenten ohne Ground an einem eindeutig aufwärts zeigenden Roof verankern. Nur die
        // gewählte Wurzel bleibt dabei unverändert; andere Roof-Flächen derselben Shell dürfen die
        // Topologie durchaus zum Flip zwingen (z. B. Untersichten/komplexe Dachgeometrien).
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi] || !IsUpwardRoof(mesh.Blocks[bi]))
                continue;
            componentMembers.Clear();
            if (!PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers))
            {
                failure = new("orientation-conflict", bi);
                return false;
            }
            foreach (int m in componentMembers)
                componentOf[m] = componentId;
            componentId++;
        }
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi])
                continue;
            componentMembers.Clear();
            if (!PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers))
            {
                failure = new("orientation-conflict", bi);
                return false;
            }
            foreach (int m in componentMembers)
                componentOf[m] = componentId;
            componentId++;
        }

        // 5. Ergebnis vollständig im Scratch-Zustand fertigstellen, danach gemeinsam anwenden.
        var fullyStitched = new bool[blockCount];
        for (int bi = 0; bi < blockCount; bi++)
            fullyStitched[bi] = ringsPerBlock[bi].Count > 0
                && ringsPerBlock[bi].All(ring => ring.All(pairedHalfEdges.Contains));

        // Transaktionaler Commit: erst ab hier wird irgendein dauerhafter Mesh-/Blockzustand
        // verändert. Jeder vorherige Fehler hinterlässt das Gesamtmodell bitgenau unverändert.
        for (int bi = 0; bi < blockCount; bi++)
        {
            mesh.Blocks[bi].ComponentId = componentOf[bi];
            mesh.Blocks[bi].FullyStitched = fullyStitched[bi];
        }
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (!flip[bi]) continue;
            var block = mesh.Blocks[bi];
            mesh.FlipBlockWinding(block);
            block.Plane = block.Plane.Flipped();
        }

        // openHalfEdges wurde bereits in Schritt 3 gesammelt, BEVOR obige Flips angewendet wurden.
        // FlipBlockWinding vertauscht Ecke 0↔1 (samt Fixed-Bits) je Dreieck eines geflippten Blocks --
        // ein vorher gemerkter Halbkantenindex zeigt seither auf die falsche (ggf. gar nicht mehr
        // fixierte) Ecke desselben Dreiecks. Ohne diese Nachfuehrung meldet der Rueckgabewert
        // scheinbar offene Randkanten, die tatsaechlich laengst gepaarte, interne Kanten sind.
        for (int i = 0; i < openHalfEdges.Count; i++)
        {
            int edge = openHalfEdges[i];
            int owner = mesh.TriSurface[SolidMesh.TriangleOf(edge)];
            if (owner >= 0 && flip[owner])
                openHalfEdges[i] = SolidMesh.RemapAfterFlip(edge);
        }

        return true;
    }

    private static void AddPair(
        SolidMesh mesh,
        EdgeOwner first,
        EdgeOwner second,
        List<SurfacePair> pairs,
        BitSet pairedHalfEdges)
    {
        bool sameDirection = mesh.OriginVertex(first.HalfEdge) == mesh.OriginVertex(second.HalfEdge);
        pairs.Add(new SurfacePair(first, second, sameDirection));
        pairedHalfEdges.Set(first.HalfEdge);
        pairedHalfEdges.Set(second.HalfEdge);
    }

    /// <summary>
    /// Verhindert, dass zwei deckungsgleiche koplanare Flächen allein wegen identischer globaler
    /// Rand-IDs als Solid-Nachbarn gelten. Bei echten koplanaren Nachbarn zeigen die beiden
    /// flächeninneren Richtungen quer zur gemeinsamen Kante voneinander weg; bei einer Überdeckung
    /// zeigen sie auf dieselbe Seite. Nicht-koplanare Flächen dürfen regulär gepaart werden.
    /// </summary>
    private static bool CanPair(SolidMesh mesh, EdgeOwner first, EdgeOwner second)
    {
        var firstBlock = mesh.Blocks[first.Block];
        var secondBlock = mesh.Blocks[second.Block];
        if (Math.Abs(firstBlock.Plane.NormalDot(secondBlock.Plane)) < 1.0 - 1e-8)
            return true;

        int a = mesh.OriginVertex(first.HalfEdge);
        int b = mesh.DestVertex(first.HalfEdge);
        var edge = mesh.GetSearchPoint(b) - mesh.GetSearchPoint(a);
        double edgeLengthSquared = Vector256.Dot(edge, edge);
        if (!(edgeLengthSquared > 1e-24))
            return false;

        var firstMidpoint = (mesh.GetSurfacePoint(firstBlock, a) + mesh.GetSurfacePoint(firstBlock, b)) * 0.5;
        var secondMidpoint = (mesh.GetSurfacePoint(secondBlock, a) + mesh.GetSurfacePoint(secondBlock, b)) * 0.5;
        var firstInward = mesh.GetSurfacePoint(firstBlock, mesh.TriVerts[first.HalfEdge]) - firstMidpoint;
        var secondInward = mesh.GetSurfacePoint(secondBlock, mesh.TriVerts[second.HalfEdge]) - secondMidpoint;

        firstInward -= edge * (Vector256.Dot(firstInward, edge) / edgeLengthSquared);
        secondInward -= edge * (Vector256.Dot(secondInward, edge) / edgeLengthSquared);
        double firstLengthSquared = Vector256.Dot(firstInward, firstInward);
        double secondLengthSquared = Vector256.Dot(secondInward, secondInward);
        if (!(firstLengthSquared > 1e-24) || !(secondLengthSquared > 1e-24))
            return false;

        double cosine = Vector256.Dot(firstInward, secondInward)
            / Math.Sqrt(firstLengthSquared * secondLengthSquared);
        return cosine < -1e-8;
    }

    private static bool IsUpwardRoof(SurfaceBlock block)
        => block.SurfaceType == SurfaceType.Roof && block.Plane.Normal[2] > 0.5;

    /// <summary>
    /// BFS-Paritätspropagation ab <paramref name="root"/>: <paramref name="root"/> selbst bekommt
    /// <c>flip=false</c>. Für jede Kante mit <c>sameDirection=true</c> muss der Nachbar den
    /// ENTGEGENGESETZTEN Flip-Status wie die aktuelle Fläche haben (beide Flächen traversieren die
    /// gemeinsame physische Kante in gleicher Richtung -- bei konsistent orientierten Rohdaten
    /// traversieren benachbarte Flächen sie eigentlich entgegengesetzt), bei
    /// <c>sameDirection=false</c> denselben. Konflikt (Ground müsste gespiegelt werden, oder
    /// widersprüchliche Paritätsforderung von zwei Seiten) -> <c>false</c>.
    /// </summary>
    private static bool PropagateOrientation(
        int root,
        List<(int neighbor, bool sameDirection)>[] adjacency,
        SolidMesh mesh,
        bool[] visited,
        bool[] flip,
        List<int> componentMembers)
    {
        visited[root] = true;
        flip[root] = false;
        componentMembers.Add(root);

        var queue = new Queue<int>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            foreach (var (neighbor, sameDirection) in adjacency[current])
            {
                bool expectedFlip = sameDirection ? !flip[current] : flip[current];

                if (!visited[neighbor])
                {
                    if (expectedFlip && mesh.Blocks[neighbor].SurfaceType == SurfaceType.Ground)
                        return false; // Ground ist konstruktiv nach unten orientiert und gesperrt.

                    visited[neighbor] = true;
                    flip[neighbor] = expectedFlip;
                    componentMembers.Add(neighbor);
                    queue.Enqueue(neighbor);
                }
                else if (flip[neighbor] != expectedFlip)
                    return false; // Paritaetswiderspruch zwischen zwei bereits besuchten Flaechen
            }
        }

        return true;
    }

    /// <summary>
    /// Läuft den Ring ab <paramref name="start"/> über dessen eigene Real↔Ghost-Randkette ab. Die
    /// Ghost-Topologie bestimmt die Fortsetzung eindeutig; mehrere Ringe dürfen denselben Vertex
    /// berühren, ohne dadurch fälschlich als non-manifold zu gelten.
    /// </summary>
    internal static bool TryCollectFixedRing(SolidMesh mesh, SurfaceBlock block, int start, out int[] ring)
    {
        ring = [];
        if (start < 0 || start >= mesh.TriVerts.Count || !mesh.IsFixed(start)
            || mesh.TriSurface[SolidMesh.TriangleOf(start)] != block.Index)
            return false;

        var result = new List<int>();
        int current = start;
        int guard = block.TriangleIndices.Count + 1;
        do
        {
            if (guard-- <= 0 || !mesh.IsFixed(current)
                || mesh.TriSurface[SolidMesh.TriangleOf(current)] != block.Index)
                return false;
            result.Add(current);
            current = mesh.NextBoundaryHalfEdge(current);
        } while (current != start);
        if (result.Count < 3)
            return false;
        ring = [.. result];
        return true;
    }

    /// <summary>Baut den eindeutigen Origin→Fixed-Halbkante-Index eines Blocks einmalig auf. Der
    /// Aufrufer darf Dictionary und Kapazität über viele Blocks hinweg wiederverwenden.</summary>
    internal static bool TryBuildFixedRingIndex(
        SolidMesh mesh, SurfaceBlock block, Dictionary<int, int> byOrigin)
    {
        byOrigin.Clear();
        // Lokale Origin -> fixierte Halbkante. Mehr als eine ausgehende Randkante desselben Blocks
        // an einem Vertex wäre eine Verzweigung/non-manifold Kontur und darf nicht durch willkürliche
        // Wahl der "ersten" Kante verborgen werden.
        // TriangleIndices statt [Start,Count)-Bereich -- siehe SurfaceBlock.Start-Doku, warum ein
        // reiner Zahlenbereich nach mesh-weitem Slot-Recycling nicht mehr verlässlich ist (genau das
        // war die Ursache für die vielen scheinbar offenen Randkanten bei eigentlich geschlossenen
        // Gebäuden).
        foreach (int t in block.TriangleIndices)
        {
            for (int c = 0; c < 3; c++)
            {
                int he = (t * 3) + c;
                if (!mesh.IsFixed(he))
                    continue;
                int origin = mesh.OriginVertex(he);
                if (origin == SolidMesh.GhostVertex || mesh.DestVertex(he) == SolidMesh.GhostVertex
                    || !byOrigin.TryAdd(origin, he))
                    return false;
            }
        }
        return true;
    }

    /// <summary>Läuft einen Ring über einen bereits validierten Fixed-Kantenindex ab. Die
    /// funktionale Origin→Kante-Abbildung benötigt kein separates Visited-Bitset: jeder fremde
    /// Zyklus überschreitet den durch die Indexgröße begrenzten Guard.</summary>
    internal static bool TryCollectFixedRing(
        SolidMesh mesh, SurfaceBlock block, int start,
        Dictionary<int, int> byOrigin, List<int> result)
    {
        result.Clear();
        if (start < 0 || start >= mesh.TriVerts.Count
            || !mesh.IsFixed(start)
            || mesh.TriSurface[SolidMesh.TriangleOf(start)] != block.Index)
            return false;

        int current = start;
        int guard = byOrigin.Count + 1;
        while (guard-- > 0)
        {
            result.Add(current);

            int dest = mesh.DestVertex(current);
            if (dest == mesh.OriginVertex(start))
            {
                if (result.Count < 3)
                    return false;
                return true;
            }

            if (!byOrigin.TryGetValue(dest, out current))
                return false;
        }

        return false;
    }
}

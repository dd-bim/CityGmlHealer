using CityGmlElements.Elements;

using CityGmlHealer.Mesh;

using System.Linq;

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
/// delegiert). Randkanten mit ≥3 Eigentümern sind non-manifold -- noch nicht behandelt, siehe TODO
/// unten.
/// </summary>
public static class Stitching
{
    /// <summary>
    /// <paramref name="openHalfEdges"/> sammelt alle Randkanten mit genau EINEM Eigentümer (echte
    /// Löcher im Solid) -- Rohmaterial für <see cref="HoleClosing"/>, das daraus geschlossene
    /// Randzyklen bildet (mehrere Flächen können gemeinsam den Rand EINES Lochs bilden).
    /// </summary>
    public static bool TryStitchAll(SolidMesh mesh, out List<int> openHalfEdges, out List<int> isolatedBlocks)
    {
        openHalfEdges = [];
        isolatedBlocks = [];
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
                    return false;
                rings.Add(ring);
            }
            ringsPerBlock[bi] = rings;
        }

        // 2. Randkanten solid-weit nach ungeordnetem Vertex-Paar gruppieren.
        var owners = new Dictionary<(int, int), List<(int block, int halfEdge)>>();
        for (int bi = 0; bi < blockCount; bi++)
        {
            foreach (var ring in ringsPerBlock[bi])
            {
                foreach (int he in ring)
                {
                    int a = mesh.OriginVertex(he), b = mesh.DestVertex(he);
                    var key = a < b ? (a, b) : (b, a);
                    if (!owners.TryGetValue(key, out var list))
                        owners[key] = list = [];
                    list.Add((bi, he));
                }
            }
        }

        // 2b. Isolierte Blöcke: KEINE einzige Kante irgendeines Rings hat einen zweiten Eigentümer --
        //     dieser Block hat ueberhaupt keine Verbindung zum Rest des Solids gefunden. Typischer Fall:
        //     eine koplanare Doppelabdeckung (Gaube/Schornstein als eigene, redundante Flaeche exakt auf
        //     einer anderen Flaeche) -- siehe OverlapResolution, das solche Blöcke als Loch in ihren Host
        //     hineinstanzt. Kein Fehlerfall an sich, nur Rohmaterial für die nächste Phase.
        for (int bi = 0; bi < blockCount; bi++)
        {
            var rings = ringsPerBlock[bi];
            if (rings.Count == 0)
                continue;

            bool anyConnected = false;
            foreach (var ring in rings)
            {
                foreach (int he in ring)
                {
                    if (owners[Key(mesh, he)].Count == 2)
                    {
                        anyConnected = true;
                        break;
                    }
                }
                if (anyConnected) break;
            }
            if (!anyConnected)
                isolatedBlocks.Add(bi);
        }

        // 3. Adjazenzgraph aus Kanten mit genau 2 Eigentümern; markiert Randkanten mit 1 Eigentümer
        //    als offen (Loch) und zaehlt Nicht-Manifold-Faelle (>=3 Eigentuemer).
        var adjacency = new List<(int neighbor, bool sameDirection)>[blockCount];
        for (int i = 0; i < blockCount; i++) adjacency[i] = [];

        foreach (var list in owners.Values)
        {
            if (list.Count == 1)
            {
                openHalfEdges.Add(list[0].halfEdge);
                continue;
            }

            if (list.Count > 2)
            {
                // Nutzer-Erkenntnis: eine Kante mit >=3 Eigentuemern bedeutet in der Praxis meist NICHT
                // eine einzelne non-manifold Flaeche, sondern dass der BuildingPart in Wirklichkeit aus
                // MEHREREN, sich nur an dieser einen Kante beruehrenden Solids besteht ("kissing
                // volumes", z. B. zwei koplanare, kuenstlich getrennte Wandstuecke je eigenem Anbau,
                // deren Naht zufaellig auf Bodenhoehe liegt). Diese Kante wird bewusst NICHT in die
                // Adjazenz aufgenommen -- jede Seite bleibt in ihrer eigenen Zusammenhangskomponente
                // (siehe Phase 4/ComponentId), die Kante bleibt in KEINER der beiden Komponenten
                // "offen" registriert (sie ist ja pro Komponente durch jeweils eine ihrer eigenen
                // Randketten bereits durchlaufen -- die andere(n) Seite(n) gehoeren zu einer anderen
                // Komponente und werden dort separat behandelt).
                continue;
            }

            var (b1, he1) = list[0];
            var (b2, he2) = list[1];
            bool sameDirection = mesh.OriginVertex(he1) == mesh.OriginVertex(he2);
            adjacency[b1].Add((b2, sameDirection));
            adjacency[b2].Add((b1, sameDirection));
        }

        // 4. BFS je Zusammenhangskomponente (durch die oben bewusst weggelassenen >=3-Eigentuemer-
        // Kanten koennen mehrere Solids in einem BuildingPart entstehen, siehe Typ-Doku). Wurzel-Wahl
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
        int componentId = 0;
        var componentMembers = new List<int>();

        bool IsSafeRoot(SurfaceBlock b) =>
            b.SurfaceType == SurfaceType.Ground || (b.SurfaceType == SurfaceType.Roof && b.Plane.Normal[2] > 0.5);

        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi] || !IsSafeRoot(mesh.Blocks[bi]))
                continue;
            componentMembers.Clear();
            if (!PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers))
                return false;
            foreach (int m in componentMembers)
                mesh.Blocks[m].ComponentId = componentId;
            componentId++;
        }
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi])
                continue;
            componentMembers.Clear();
            if (!PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers))
                return false;
            foreach (int m in componentMembers)
                mesh.Blocks[m].ComponentId = componentId;
            componentId++;
        }

        // 5. Ergebnis anwenden -- FullyStitched ZUERST bestimmen (Key ist richtungsunabhängig, aber
        //    übersichtlicher vor dem Flip berechnet), dann erst die Dreiecke drehen.
        for (int bi = 0; bi < blockCount; bi++)
        {
            mesh.Blocks[bi].FullyStitched = ringsPerBlock[bi].Count > 0
                && ringsPerBlock[bi].All(ring => ring.All(he => owners[Key(mesh, he)].Count == 2));
        }
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (!flip[bi]) continue;
            var block = mesh.Blocks[bi];
            mesh.FlipBlockWinding(block);
            block.Plane = block.Plane.Flipped();
        }

        return true;
    }

    private static (int, int) Key(SolidMesh mesh, int halfEdge)
    {
        int a = mesh.OriginVertex(halfEdge), b = mesh.DestVertex(halfEdge);
        return a < b ? (a, b) : (b, a);
    }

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
                        return false; // Ground-Flaechen duerfen nie gespiegelt werden -- echter Konflikt

                    visited[neighbor] = true;
                    flip[neighbor] = expectedFlip;
                    componentMembers.Add(neighbor);
                    queue.Enqueue(neighbor);
                }
                else if (flip[neighbor] != expectedFlip)
                {
                    return false; // Paritaetswiderspruch zwischen zwei bereits besuchten Flaechen
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Läuft den Ring ab <paramref name="start"/> (eine fixierte Halbkante dieses Rings) über die
    /// Fixed-Kanten-Kette ab: von <c>Dest(current)</c> aus wird unter den dort inzidenten Kanten
    /// dieses Blocks die ANDERE fixierte Halbkante gesucht (die mit <c>current</c> selbst, sofern sie
    /// dort inzident wäre, wird ausgeschlossen). Bricht sauber ab (liefert <c>false</c>), wenn der
    /// Ring sich nicht schließt -- Symptom einer nicht-manifold oder anderweitig fehlerhaften Fläche.
    /// </summary>
    internal static bool TryCollectFixedRing(SolidMesh mesh, SurfaceBlock block, int start, out int[] ring)
    {
        // Lokale Origin -> [fixierte Halbkanten] Nachschlagetabelle, einmalig für diesen Block.
        // TriangleIndices statt [Start,Count)-Bereich -- siehe SurfaceBlock.Start-Doku, warum ein
        // reiner Zahlenbereich nach mesh-weitem Slot-Recycling nicht mehr verlässlich ist (genau das
        // war die Ursache für die vielen scheinbar offenen Randkanten bei eigentlich geschlossenen
        // Gebäuden).
        var byOrigin = new Dictionary<int, List<int>>();
        foreach (int t in block.TriangleIndices)
        {
            for (int c = 0; c < 3; c++)
            {
                int he = (t * 3) + c;
                if (!mesh.IsFixed(he))
                    continue;
                int origin = mesh.OriginVertex(he);
                if (!byOrigin.TryGetValue(origin, out var list))
                    byOrigin[origin] = list = [];
                list.Add(he);
            }
        }

        var result = new List<int> { start };
        int current = start;
        int guard = block.TriangleIndices.Count + 16;
        while (guard-- > 0)
        {
            int dest = mesh.DestVertex(current);
            if (dest == mesh.OriginVertex(start))
            {
                ring = [.. result];
                return true;
            }

            if (!byOrigin.TryGetValue(dest, out var candidates))
            {
                ring = [];
                return false;
            }

            int next = -1;
            foreach (int candidate in candidates)
            {
                if (candidate == current) continue;
                next = candidate;
                break;
            }
            if (next < 0)
            {
                ring = [];
                return false;
            }

            result.Add(next);
            current = next;
        }

        ring = [];
        return false;
    }
}

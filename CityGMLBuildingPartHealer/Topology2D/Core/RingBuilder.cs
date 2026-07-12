namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Baut aus der gerichteten Kantenmenge EINER einzelnen Kontur (<see cref="SurfaceContour.Edges"/>)
/// eine array-basierte Ring-Struktur (Origin-/Next-Halbkanten je Ring, Design Break „SurfaceContour-
/// Neugestaltung", Schritt S1) — Hub-sicher: ein Vertex kann innerhalb EINER Kontur mehr als eine
/// ausgehende Kante haben ("Fork"/Pinch, zwei sonst getrennte Randschleifen derselben Fläche
/// berühren sich in einem Punkt, empirisch 44 Vorkommen in DDn, siehe <see cref="GlobalTriangleMesh.TryBuild"/>,
/// Design Break M4). Bewusst eine EIGENSTÄNDIGE Kopie der dortigen Hub-Logik (nicht per Referenz
/// geteilt) — <see cref="GlobalTriangleMesh.TryBuild"/> bleibt in diesem Schritt unangetastet, die
/// Konsolidierung auf eine gemeinsame Implementierung ist ein späterer, eigener Schritt (S3).
/// </summary>
internal static class RingBuilder
{
    /// <summary>
    /// Zerlegt <paramref name="edges"/> in einen oder mehrere geschlossene Ringe. Liefert
    /// <paramref name="origin"/>/<paramref name="next"/> (Halbkanten: Ursprungsvertex bzw. Index der
    /// nächsten Halbkante im selben Ring) und <paramref name="ringStart"/> (eine Halbkante je Ring,
    /// von der aus der Ring über <paramref name="next"/> vollständig ablaufbar ist). Liefert
    /// <c>false</c>, wenn die Kantenmenge nicht restlos in eindeutige, geschlossene Ringe zerfällt
    /// (z. B. eine offene Kette oder ein Hub, dessen Schleifen einen weiteren, unbehandelten Hub
    /// kreuzen) — Sicherheitsnetz, kein Raten.
    /// </summary>
    public static bool TryBuildRings(HashSet<OrientedEdge> edges, out int[] origin, out int[] next, out int[] ringStart)
    {
        origin = [];
        next = [];
        ringStart = [];
        if (edges.Count == 0)
            return false;

        var outgoing = new Dictionary<int, List<int>>(edges.Count);
        foreach (var edge in edges)
        {
            if (!outgoing.TryGetValue(edge.Source, out var list))
            {
                list = new List<int>(1);
                outgoing[edge.Source] = list;
            }
            list.Add(edge.Target);
        }

        List<int>? hubs = null;
        foreach (var kv in outgoing)
        {
            if (kv.Value.Count > 1)
            {
                hubs ??= [];
                hubs.Add(kv.Key);
            }
        }

        var originList = new List<int>(edges.Count);
        var nextList = new List<int>(edges.Count);
        var ringStarts = new List<int>();

        void BuildRing(List<int> ringVertices)
        {
            int count = ringVertices.Count - 1; // letzter Eintrag wiederholt den ersten (Ringschluss)
            int firstHalfEdge = originList.Count;
            for (int i = 0; i < count; i++)
            {
                int halfEdge = originList.Count;
                originList.Add(ringVertices[i]);
                nextList.Add(i == count - 1 ? firstHalfEdge : halfEdge + 1);
            }
            ringStarts.Add(firstHalfEdge);
        }

        if (hubs != null)
        {
            foreach (int hub in hubs)
            {
                if (!outgoing.TryGetValue(hub, out var targets))
                    continue; // von einem vorherigen Hub bereits mit aufgelöst
                var ringsForHub = new List<List<int>>(targets.Count);
                foreach (int target in targets)
                {
                    if (!TryTraceLoop(hub, target, outgoing, out var ringVertices))
                        return false;
                    ringsForHub.Add(ringVertices);
                }
                outgoing.Remove(hub);

                foreach (var ringVertices in ringsForHub)
                    BuildRing(ringVertices);
            }
        }

        // Restliche, gewöhnliche Ringe (jeder Vertex genau eine ausgehende Kante).
        while (outgoing.Count > 0)
        {
            var enumerator = outgoing.Keys.GetEnumerator();
            enumerator.MoveNext();
            int startNode = enumerator.Current;
            enumerator.Dispose();

            var ringVertices = new List<int> { startNode };
            int currentNode = startNode;
            do
            {
                if (!outgoing.Remove(currentNode, out var targets) || targets.Count != 1)
                    return false; // offene Kette statt geschlossenem Ring

                currentNode = targets[0];
                ringVertices.Add(currentNode);
            } while (currentNode != startNode);

            BuildRing(ringVertices);
        }

        origin = [.. originList];
        next = [.. nextList];
        ringStart = [.. ringStarts];
        return true;
    }

    /// <summary>
    /// Verfolgt, für einen Hub innerhalb einer einzelnen Kontur, eine seiner ausgehenden Kanten
    /// (<paramref name="hub"/>→<paramref name="firstTarget"/>) als eigenständige Schleife zurück zum
    /// Hub — Zwischenknoten dürfen dabei nur genau eine ausgehende Kante haben (sonst ein weiterer,
    /// hier noch unbehandelter Hub: mehrdeutig, Abbruch). Entfernt bei Erfolg alle Zwischenknoten aus
    /// <paramref name="outgoing"/> (verbraucht); der Hub selbst bleibt unangetastet (der Aufrufer
    /// entfernt ihn erst, nachdem ALLE seine Kanten aufgelöst wurden). Liefert die Vertexfolge
    /// inklusive Hub am Anfang UND Ende (Ringschluss).
    /// </summary>
    private static bool TryTraceLoop(int hub, int firstTarget, Dictionary<int, List<int>> outgoing, out List<int> ringVertices)
    {
        ringVertices = [hub, firstTarget];
        if (firstTarget == hub)
            return true; // entartete Selbstschleife (theoretischer Grenzfall)

        int current = firstTarget;
        var consumed = new List<int>(4);
        int guard = outgoing.Count + 4;
        while (current != hub)
        {
            if (guard-- <= 0)
                return false;
            if (!outgoing.TryGetValue(current, out var candidates) || candidates.Count != 1)
                return false; // weiterer Hub oder abgerissene Kette

            consumed.Add(current);
            current = candidates[0];
            ringVertices.Add(current);
        }

        foreach (int v in consumed)
            outgoing.Remove(v);
        return true;
    }
}

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Setzt übrig gebliebene, nicht direkt gematchte Randkanten eines <c>BuildingPart</c>
/// (aus <c>BuildingPartSolid.FindHolesAndOrientSurfaces</c>, über einen gemeinsamen
/// <see cref="BoundaryGraph"/>, Design Break Schritt 7) zu geschlossenen Ringen zusammen.
/// "Sicher" bedeutet hier: nur Ringe, die eindeutig ohne Mehrdeutigkeit rekonstruierbar sind
/// (jeder durchlaufene Vertex hat höchstens einen ein- und einen ausgehenden Kandidaten) werden
/// extrahiert; an nicht-mannigfaltigen Verzweigungspunkten bleiben die betroffenen Kanten bewusst
/// unangetastet im <see cref="BoundaryGraph"/> zurück, statt eine möglicherweise falsche
/// Ringzuordnung zu raten.
/// </summary>
public static class RingFinder
{
    /// <summary>
    /// Extrahiert alle eindeutig sicheren Ringe aus <paramref name="boundary"/> (werden dort
    /// entfernt) und liefert sie in Umlaufreihenfolge zurück. Liefert <c>false</c>, wenn ein
    /// Vertex Grad 1 oder ungeraden Grad hat (topologisch inkonsistent, kein gültiger
    /// Randkanten-Graph) — nicht, wenn schlicht Kanten übrig bleiben, das ist normal bei
    /// nicht-mannigfaltigen Verzweigungen und wird über <paramref name="boundary"/> signalisiert.
    /// </summary>
    public static bool TryExtractSafeRings(BoundaryGraph boundary, out List<List<(int Vertex, int SurfaceIndex)>> safeRings)
    {
        safeRings = [];
        if (boundary.Count == 0) return true;

        // Validitätsprüfung: Grad 1 oder ungerader Grad ist topologisch inkonsistent. Snapshot vor
        // jeder Extraktion (TouchedVertices ändert sich sonst während der Iteration).
        foreach (int vertex in new List<int>(boundary.TouchedVertices))
        {
            int total = boundary.Degree(vertex);
            if (total == 1 || (total & 1) != 0)
                return false;
        }

        // Start-Snapshot der Kanten: Entfernungen während der Extraktion dürfen diese Aufzählung
        // nicht beeinflussen (sonst "Collection was modified"-Ausnahme bzw. übersprungene Kanten).
        var startEdges = new List<OrientedEdge>(boundary.Entries.Keys);
        var visitedInWalk = new HashSet<OrientedEdge>();

        foreach (var startEdge in startEdges)
        {
            // Bereits von einer vorher in dieser Schleife extrahierten Ringschleife verbraucht.
            if (!boundary.Entries.ContainsKey(startEdge))
                continue;

            // Phase 1: rein prüfend, ohne zu mutieren — jeder durchlaufene Vertex muss In- UND
            // Out-Grad <= 1 haben und eine eindeutige Fortsetzung bieten, sonst ist der Pfad an
            // einer nicht-mannigfaltigen Verzweigung nicht sicher schließbar.
            bool isPathSafe = true;
            var currentEdge = startEdge;
            visitedInWalk.Clear();
            while (true)
            {
                visitedInWalk.Add(currentEdge);
                int target = currentEdge.Target;
                if (boundary.InDegree(target) > 1 || boundary.OutDegree(target) > 1)
                {
                    isPathSafe = false;
                    break;
                }
                if (!boundary.TryGetSingleOutgoing(target, out var nextEdge))
                {
                    isPathSafe = false;
                    break;
                }
                if (visitedInWalk.Contains(nextEdge))
                    break; // Ring schließt sich sauber.
                currentEdge = nextEdge;
            }

            if (!isPathSafe)
                continue;

            // Phase 2: identischer Pfad, diesmal mit Entnahme aus dem Boundary-Graph. Da jeder
            // Vertex entlang eines sicheren Pfads global (nicht nur lokal) Grad (1,1) hat, gehört er
            // ausschließlich zu DIESEM Ring — das Entfernen einer Kante kann den weiteren Verlauf
            // daher nie verändern (siehe Design-Break-Schritt-7-Plan, Abschnitt "Ordnungs-Sicherheit").
            var currentRing = new List<(int Vertex, int SurfaceIndex)>();
            currentEdge = startEdge;
            while (true)
            {
                boundary.Remove(currentEdge, out int surface);
                currentRing.Add((currentEdge.Source, surface));

                if (!boundary.TryGetSingleOutgoing(currentEdge.Target, out var nextEdge))
                    break;
                currentEdge = nextEdge;
            }

            safeRings.Add(currentRing);
        }

        return true;
    }
}

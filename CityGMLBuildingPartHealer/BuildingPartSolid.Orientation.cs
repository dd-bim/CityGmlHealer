using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{
    #region Find Holes

    /// <summary>
    /// Fügt die einzeln aufgebauten Surface-Contouren zu einem zusammenhängenden, korrekt
    /// orientierten Solid zusammen. Ablauf: (1) kollineare Randpunkte zwischen ALLEN teilnehmenden
    /// Flächen synchronisieren (<see cref="SynchronizeCollinearPoints"/>) — Vorbedingung dafür, dass
    /// ein gemeinsamer physischer Rand auf beiden Seiten in dieselben Teilkanten zerfällt; (2) einen
    /// Adjazenzgraphen zwischen Flächen aus deren gemeinsamen Kanten aufbauen
    /// (<see cref="TryBuildAdjacency"/>); (3) die Orientierung per BFS-Paritätspropagation über
    /// diesen Graphen konsistent festlegen (<see cref="TryPropagateOrientation"/>) — ersetzt einen
    /// früheren gierigen, sequenziellen Walk, dessen Ergebnis von der (nicht garantierten)
    /// Aufzählungsreihenfolge eines <c>HashSet&lt;OrientedEdge&gt;</c> abhing; (4) aus dem finalen,
    /// konsistent orientierten Zustand einmalig die offene Randkantenmenge aufbauen. Übrig
    /// bleibende, nicht gematchte Randkanten werden über <see cref="RingFinder.TryExtractSafeRings"/>
    /// zu Ringen zusammengesetzt und entweder bestehenden Surfaces zugeordnet oder als neue
    /// Roof-Surfaces (echte Löcher) angelegt. Befüllt außerdem <see cref="PointSurfaces"/>
    /// (welche Surfaces an welchem Vertex zusammentreffen), die Grundlage für
    /// <see cref="RecalculatePoints"/>.
    /// </summary>
    private bool FindHolesAndOrientSurfaces()
    {
        var grounds = new BitSet();
        var walls = new BitSet();
        var roofs = new BitSet();
        for (int i = 0; i < SurfaceTypes.Count; i++)
        {
            if (SurfaceErrors[i] != SurfaceError.None)
                continue;

            if (SurfaceContours[i].IsInValid)
            {
                SurfaceErrors[i] = SurfaceError.InvalidTopology;
                continue;
            }

            switch (SurfaceTypes[i])
            {
                case SurfaceType.Ground:
                    grounds.Add(i);
                    break;
                case SurfaceType.Wall:
                    walls.Add(i);
                    break;
                case SurfaceType.Roof:
                    roofs.Add(i);
                    break;
            }
        }

        if (grounds.Count == 0 || walls.Count < 3 || roofs.Count == 0)
        {
#if DEBUG
            Diagnostics.PreCheck++;
#endif
            return false;
        }

        var pointSpan = CollectionsMarshal.AsSpan(Points);

        var participants = new BitSet();
        participants.UnionWith(grounds);
        participants.UnionWith(walls);
        participants.UnionWith(roofs);

        SynchronizeCollinearPoints(participants, pointSpan);

        if (!TryBuildAdjacency(participants, out var adjacency, out int conflictA, out int conflictB))
        {
#if DEBUG
            Diagnostics.AdjacencyConflict++;
#endif
            SurfaceErrors[conflictA] |= SurfaceError.InvalidTopology;
            SurfaceErrors[conflictB] |= SurfaceError.InvalidTopology;
            return false;
        }

        if (!TryPropagateOrientation(participants, grounds, adjacency, out conflictA, out conflictB))
        {
#if DEBUG
            Diagnostics.PropagationConflict++;
#endif
            SurfaceErrors[conflictA] |= SurfaceError.InvalidTopology;
            SurfaceErrors[conflictB] |= SurfaceError.InvalidTopology;
            return false;
        }

        // Offene Randkantenmenge einmalig aus dem finalen, konsistent orientierten Zustand
        // aufbauen (ersetzt die frühere inkrementelle Pflege während des Walks): pro Kante prüfen,
        // ob ihre gespiegelte Gegenrichtung bei einer anderen Fläche schon registriert ist —
        // falls ja, ist es eine gematchte Innenkante (beide Endpunkte gehören beiden Flächen),
        // sonst eine (vorläufig) offene Randkante. Reihenfolge-unabhängig: für jedes Kantenpaar ist
        // das Ergebnis dasselbe, unabhängig davon, welche der beiden zuerst verarbeitet wird.
        var edges = new Dictionary<OrientedEdge, int>();
        var usedVertices = new BitSet[VertexCount];
        for (int i = 0; i < usedVertices.Length; i++)
        {
            usedVertices[i] = new BitSet();
        }

        foreach (int s in participants)
        {
            foreach (var edge in SurfaceContours[s].Edges)
            {
                var flipped = edge.Flipped;
                if (edges.Remove(flipped, out int otherSurface))
                {
                    usedVertices[edge.Source].Add(otherSurface);
                    usedVertices[edge.Source].Add(s);
                    usedVertices[edge.Target].Add(otherSurface);
                    usedVertices[edge.Target].Add(s);
                    continue;
                }
                edges[edge] = s;
            }
        }

        PointSurfaces.AddRange(usedVertices);

        if (edges.Count == 0)
        {
            // All edges are connected, so the mesh is closed
            return true;
        }

        // Schließe Ringe
        if (!RingFinder.TryExtractSafeRings(edges, out var rings))
        {
#if DEBUG
            Diagnostics.RingFinderFail++;
#endif
            return false;
        }

        // Versuche Ringe den Surfaces zuzuordnen
        for (int i = 0; i < rings.Count; i++)
        {
            List<(int Vertex, int SurfaceIndex)>? ring = rings[i];
            var surfacesInRing = new BitSet(ring.Count);
            foreach (var (_, surfaceIndex) in ring)
            {
                surfacesInRing.Add(surfaceIndex);
            }

            // Process each extracted ring
            int minSurfaceIndex = -1;
            double minSumSq = double.MaxValue;

            foreach (int surfaceIndex in surfacesInRing)
            {
                double sum = 0;
                var plane = SurfacePlanes[surfaceIndex];
                foreach (var (pi, _) in ring)
                {
                    var dist = plane.DistanceToPoint(pointSpan[pi]);
                    double distSq = dist * dist;
                    if (distSq > Precision.PlaneThresholdSquared)
                    {
                        sum = double.MaxValue;
                        break;
                    }
                    sum += distSq;
                }
                if (sum < minSumSq)
                {
                    minSumSq = sum;
                    minSurfaceIndex = surfaceIndex;
                }
            }
            if (minSurfaceIndex < 0)
                continue;

            int src = ring[^1].Vertex;
            var contourEdges = SurfaceContours[minSurfaceIndex].Edges;
            var contourPoints = SurfaceContours[minSurfaceIndex].PointIndices;
            var newPoints = new BitSet();
            foreach (var (tgt, surfaceIndex) in ring)
            {
                var edge = new OrientedEdge() { Source = src, Target = tgt };
                if (contourEdges.Remove(edge))
                {
                    contourPoints.Remove(tgt);
                    contourPoints.Remove(src);
                }
                else
                {
                    contourEdges.Add(edge.Flipped);
                    newPoints.Add(src);
                    newPoints.Add(tgt);
                }
                src = tgt;
            }
            contourPoints.UnionWith(newPoints);
            rings.RemoveAt(i);
            i--;
        }

        // Offene Ringe werden neues Surface
        foreach (var ring in rings)
        {

            int src = ring[^1].Vertex;
            var contourPoints = new BitSet();
            var contourEdges = new HashSet<OrientedEdge>(ring.Count);
            // orderedPoints in Ring-Umlaufreihenfolge — CalculatePolygonArea benötigt
            // die Polygonreihenfolge, nicht die (sortierte) BitSet-Reihenfolge
            var orderedPoints = new List<Vector256<double>>(ring.Count);
            foreach (var (tgt, surfaceIndex) in ring)
            {
                var edge = new OrientedEdge() { Source = tgt, Target = src };
                contourEdges.Add(edge);
                src = tgt;
                if (contourPoints.Add(src))
                    orderedPoints.Add(pointSpan[src]);
            }

            if (!IPlane.TryCreate(PlaneKind.General, Precision, pointSpan, contourPoints, out var plane) || plane is null)
            {
#if DEBUG
                Diagnostics.PlaneFail++;
#endif
                return false;
            }

            var area = VectorExtensions.CalculatePolygonArea(CollectionsMarshal.AsSpan(orderedPoints), plane.Normal);
            var newSurfaceId = NewSurfaceId();
            SurfaceGmlIds.Add(newSurfaceId);
            SurfaceTypes.Add(SurfaceType.Roof);
            SurfaceAttributes.Add([]);
            SurfaceErrors.Add(SurfaceError.None);
            SurfaceCorrections.Add(SurfaceCorrection.NewSurface);
            SurfaceTriangleIndices.Add([]); // Wird später gefüllt, wenn die Dreiecksvermaschung stattfindet
            SurfacePlanes.Add(plane!);
            var contour = new SurfaceContour(contourPoints, contourEdges, area);
            SurfaceContours.Add(contour);
        }

#if DEBUG
        if (edges.Count != 0)
            Diagnostics.LeftoverEdgesAtEnd++;
        else
            Diagnostics.SuccessViaRings++;
#endif
        return edges.Count == 0;
    }

#if DEBUG
    /// <summary>Temporäre Batch-Diagnose zur Kategorisierung der Fehlschlagsursachen in <see cref="FindHolesAndOrientSurfaces"/>.</summary>
    public static class Diagnostics
    {
        public static int PreCheck;
        public static int AdjacencyConflict;
        public static int PropagationConflict;
        public static int RingFinderFail;
        public static int PlaneFail;
        public static int LeftoverEdgesAtEnd;
        public static int SuccessViaRings;
        public static int NonManifoldConflicts;
        public static int PairFlipConflicts;

        public static void PrintSummary()
        {
            Console.WriteLine("=== FindHolesAndOrientSurfaces Diagnostics ===");
            Console.WriteLine($"  PreCheck (grounds/walls/roofs Mindestanzahl): {PreCheck}");
            Console.WriteLine($"  Adjacency-Konflikt (davon Non-Manifold={NonManifoldConflicts}, PairFlip={PairFlipConflicts}): {AdjacencyConflict}");
            Console.WriteLine($"  Propagation-Konflikt (BFS-Rückkante inkonsistent): {PropagationConflict}");
            Console.WriteLine($"  RingFinder fehlgeschlagen: {RingFinderFail}");
            Console.WriteLine($"  Plane-Erstellung für neue Dachfläche fehlgeschlagen: {PlaneFail}");
            Console.WriteLine($"  Übrig gebliebene Kanten am Ende (nicht alle Ringe zugeordnet): {LeftoverEdgesAtEnd}");
            Console.WriteLine($"  Erfolgreich über Ring-Verarbeitung: {SuccessViaRings}");
        }
    }
#endif

    /// <summary>
    /// Gleicht kollineare Randpunkte zwischen ALLEN teilnehmenden Flächen ab (nicht nur paarweise
    /// nach Typ wie zuvor — auch Ground↔Roof, das früher übersprungen wurde), bis zu einem Fixpunkt:
    /// jede Fläche erhält Punkte nachgetragen, die eine andere Fläche als echte Ecke braucht, die
    /// diese Fläche selbst beim Heilen aber als lokal redundant (kollinear) entfernt hatte
    /// (<see cref="Partition.GetComponentRings"/> im DCEL-Pfad bzw. der äquivalente Reject-und-
    /// Fallback im Array-Fastpath). Vorbedingung für <see cref="TryBuildAdjacency"/>: erst danach
    /// zerfällt ein gemeinsamer physischer Rand auf beiden Seiten garantiert in dieselben
    /// Teilkanten, sodass ein exakter Vertex-Paar-Vergleich sie als zusammengehörig erkennt.
    /// </summary>
    private void SynchronizeCollinearPoints(BitSet participants, ReadOnlySpan<Vector256<double>> pointSpan)
    {
        // Sicherheits-Obergrenze gegen theoretisch mögliches Nicht-Konvergieren an
        // Toleranzgrenzen (Flattern zwischen zwei knapp unterschiedlichen Rundungsentscheidungen):
        // best effort, kein hartes Abbruchkriterium — bei Erreichen wird mit dem bis dahin
        // erreichten (in der Praxis nahezu immer bereits vollständigen) Stand weitergemacht.
        int guard = participants.Count + 4;
        bool changed;
        do
        {
            changed = false;
            foreach (int si in participants)
            {
                var contourI = SurfaceContours[si];
                foreach (int sj in participants)
                {
                    if (si == sj) continue;
                    if (contourI.AddCollinearPoints(Precision, pointSpan, SurfaceContours[sj].PointIndices))
                        changed = true;
                }
            }
        } while (changed && guard-- > 0);
    }

    /// <summary>
    /// Baut den Adjazenzgraphen zwischen allen teilnehmenden Flächen EINMALIG aus deren (bereits
    /// kollinear-synchronisierten) Kantenmengen auf: Schlüssel ist das ungerichtete Vertex-Paar
    /// jeder Kante. Ein korrekter, geschlossener 2-Manifold-Rand hat pro Schlüssel genau zwei
    /// Einträge (die zwei angrenzenden Flächen); aus deren relativer Richtung ergibt sich, ob genau
    /// eine der beiden Flächen gespiegelt werden muss, um konsistent zum Nachbarn zu passen. Mehr
    /// als zwei Einträge am selben Schlüssel (echter Non-Manifold-Fund, zuvor unsichtbar) oder
    /// mehrere gemeinsame Kanten desselben Flächenpaars mit widersprüchlicher Parität werden als
    /// Konflikt gemeldet, statt (wie zuvor) stillschweigend eine zufällig zuerst gefundene Kante
    /// gewinnen zu lassen.
    /// </summary>
    private bool TryBuildAdjacency(
        BitSet participants,
        out Dictionary<int, List<(int Neighbor, bool Flip)>> adjacency,
        out int conflictA,
        out int conflictB)
    {
        adjacency = new Dictionary<int, List<(int, bool)>>();
        conflictA = -1;
        conflictB = -1;

        var edgeOwners = new Dictionary<(int, int), (int Surface, bool Dir, int Count)>();
        var pairFlip = new Dictionary<(int, int), bool>();

        foreach (int s in participants)
        {
            foreach (var edge in SurfaceContours[s].Edges)
            {
                bool dir = edge.Source < edge.Target;
                var key = dir ? (edge.Source, edge.Target) : (edge.Target, edge.Source);

                if (!edgeOwners.TryGetValue(key, out var owner))
                {
                    edgeOwners[key] = (s, dir, 1);
                    continue;
                }

                if (owner.Count >= 2)
                {
                    // Dritter (oder weiterer) Eintrag für dasselbe Vertex-Paar: echter
                    // Non-Manifold-Fund (mehr als zwei Flächen teilen sich dieselbe Kante).
                    edgeOwners[key] = (owner.Surface, owner.Dir, owner.Count + 1);
                    conflictA = owner.Surface;
                    conflictB = s;
#if DEBUG
                    Diagnostics.NonManifoldConflicts++;
#endif
                    return false;
                }

                edgeOwners[key] = (owner.Surface, owner.Dir, 2);

                // Gleiche Richtung relativ zum (min,max)-Schlüssel = beide Flächen durchlaufen die
                // Kante aktuell in derselben absoluten Richtung = inkonsistent, eine muss gespiegelt
                // werden. Entgegengesetzte Richtung = bereits korrekt zueinander orientiert.
                bool flip = owner.Dir == dir;
                var pairKey = owner.Surface < s ? (owner.Surface, s) : (s, owner.Surface);
                if (pairFlip.TryGetValue(pairKey, out bool existingFlip))
                {
                    if (existingFlip != flip)
                    {
                        // Zwei gemeinsame Kanten desselben Flächenpaars widersprechen sich in der
                        // geforderten Parität — echter, hier lokal erkannter Orientierungskonflikt.
                        conflictA = pairKey.Item1;
                        conflictB = pairKey.Item2;
#if DEBUG
                        Diagnostics.PairFlipConflicts++;
#endif
                        return false;
                    }
                    continue;
                }

                pairFlip[pairKey] = flip;
                AddAdjacencyEntry(adjacency, owner.Surface, s, flip);
                AddAdjacencyEntry(adjacency, s, owner.Surface, flip);
            }
        }

        return true;
    }

    private static void AddAdjacencyEntry(Dictionary<int, List<(int, bool)>> adjacency, int from, int to, bool flip)
    {
        if (!adjacency.TryGetValue(from, out var list))
        {
            list = new List<(int, bool)>(4);
            adjacency[from] = list;
        }
        list.Add((to, flip));
    }

    /// <summary>
    /// Legt die Orientierung jeder teilnehmenden Fläche konsistent über den gesamten
    /// Adjazenzgraphen fest (<see cref="TryBuildAdjacency"/>), statt sie — wie zuvor — Fläche für
    /// Fläche anhand der zufälligen Aufzählungsreihenfolge einer <c>HashSet&lt;OrientedEdge&gt;</c>
    /// zu erraten. Eine BFS pro Zusammenhangskomponente (Stil aus <c>Triangulation.Faces.cs</c>,
    /// <c>Queue&lt;int&gt;</c> + <see cref="BitSet"/>) propagiert einen Flip-Status von einer
    /// Ground-Fläche (Flip <c>false</c>) aus; unbesuchte Flächen nach Abschluss einer Komponente
    /// starten eine neue BFS. Trifft die BFS eine bereits besuchte Fläche über eine andere
    /// Graphkante erneut, wird nur noch Konsistenz geprüft — ein Widerspruch ist ein echter,
    /// lokalisierbarer Orientierungskonflikt (heute durch die alte Walk-Reihenfolge zufällig an
    /// einer unbeteiligten dritten Fläche sichtbar geworden statt hier).
    /// </summary>
    private bool TryPropagateOrientation(
        BitSet participants,
        BitSet grounds,
        Dictionary<int, List<(int Neighbor, bool Flip)>> adjacency,
        out int conflictA,
        out int conflictB)
    {
        conflictA = -1;
        conflictB = -1;

        var flipOf = new bool[SurfaceTypes.Count];
        var visited = new BitSet();
        var remaining = participants.Clone();
        var queue = new Queue<int>(participants.Count);

        while (remaining.Any)
        {
            var groundSeeds = grounds.Intersect(remaining);
            if (!groundSeeds.TryGetFirst(out int root))
            {
                remaining.TryGetFirst(out root);
            }

            flipOf[root] = false;
            visited.Add(root);
            remaining.Remove(root);
            queue.Enqueue(root);

            while (queue.TryDequeue(out int current))
            {
                if (!adjacency.TryGetValue(current, out var neighbors))
                    continue;

                foreach (var (neighbor, flip) in neighbors)
                {
                    bool expectedFlip = flipOf[current] ^ flip;
                    if (visited.Contains(neighbor))
                    {
                        if (flipOf[neighbor] != expectedFlip)
                        {
                            conflictA = current;
                            conflictB = neighbor;
                            return false;
                        }
                        continue;
                    }

                    flipOf[neighbor] = expectedFlip;
                    visited.Add(neighbor);
                    remaining.Remove(neighbor);
                    queue.Enqueue(neighbor);
                }
            }
        }

        foreach (int s in participants)
        {
            if (!flipOf[s]) continue;
            SurfaceContours[s] = SurfaceContours[s].InvertedOrientation();
            SurfacePlanes[s] = SurfacePlanes[s].Flipped();
        }

        return true;
    }

    #endregion
}

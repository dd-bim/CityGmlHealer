using CityGmlGeometry;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Bidirektionale, array-basierte Halbkantenstruktur über alle an einer Heilung teilnehmenden
/// Surfaces eines <see cref="BuildingPartSolid"/> (Fundament-Schritt, additiv neben der bestehenden
/// <c>TryBuildAdjacency</c>/<c>TryPropagateOrientation</c>-Pipeline in
/// <c>BuildingPartSolid.Orientation.cs</c> aufgebaut — beeinflusst deren Ergebnis noch nicht).
/// Manifold-Solid-Annahme direkt in der Array-Form kodiert: <see cref="Twin"/> und
/// <see cref="Surface"/> liefern je Halbkante einen einzelnen Wert (kein Set/List) — jede Halbkante
/// gehört genau einer Fläche und hat höchstens ein Twin. Polygone mit Löchern sind über mehrere,
/// pro Surface unabhängige Ring-Zyklen abbildbar (<see cref="Ring"/>, Ring 0..n je Surface).
/// Bidirektional: jede Halbkante kennt ihre Surface (<see cref="Surface"/>), jede Surface kennt ihre
/// Halbkanten (<see cref="RingCount"/>/<see cref="RingStart"/> plus Ringlauf über <see cref="Next"/>);
/// jeder Vertex kennt mindestens eine ausgehende Halbkante (<see cref="VertexHalfEdge"/>), volle
/// Zirkulation um den Vertex ist über <c>Next(Twin(he))</c> ableitbar (Standard-Halbkanten-Idiom),
/// ein separates Prev-Array ist für dieses Fundament nicht nötig.
/// </summary>
public sealed class HalfEdgeMesh
{
    private readonly List<int> _origin = [];
    private readonly List<int> _next = [];
    private readonly List<int> _twin = [];
    private readonly List<int> _surface = [];
    private readonly List<int> _ring = [];

    private int[] _surfaceRingOffset = [];
    private int[] _ringStartHalfEdge = [];
    private int[] _vertexFirstHalfEdge = [];

    public int HalfEdgeCount => _origin.Count;

    public int Origin(int halfEdge) => _origin[halfEdge];
    public int Next(int halfEdge) => _next[halfEdge];
    public int Twin(int halfEdge) => _twin[halfEdge];
    public int Surface(int halfEdge) => _surface[halfEdge];
    public int Ring(int halfEdge) => _ring[halfEdge];
    public bool IsBoundary(int halfEdge) => _twin[halfEdge] < 0;

    /// <summary>
    /// Ob diese Halbkante und ihr Twin denselben Vertex als Ursprung haben (also die geteilte
    /// Kante in absolut GLEICHER statt entgegengesetzter Richtung durchlaufen) — reiner
    /// Index-Zufall (abhängig davon, welcher Endpunkt den kleineren globalen Punktindex hat),
    /// KEIN Fehlersignal für sich genommen. Erst die Paritäts-Konsistenz über einen ganzen Zyklus
    /// hinweg (<see cref="TryValidateOrientationParity"/>, analog <c>TryPropagateOrientation</c>)
    /// entscheidet, ob ein echter Orientierungskonflikt vorliegt.
    /// </summary>
    public bool RequiresFlip(int halfEdge) => _origin[halfEdge] == _origin[_twin[halfEdge]];

    public int RingCount(int surface) => _surfaceRingOffset[surface + 1] - _surfaceRingOffset[surface];

    /// <summary>Liefert eine Halbkante, von der aus der <paramref name="ringIndex"/>-te Ring dieser Surface (0 = zuerst gefunden) über <see cref="Next"/> vollständig ablaufbar ist.</summary>
    public int RingStart(int surface, int ringIndex) => _ringStartHalfEdge[_surfaceRingOffset[surface] + ringIndex];

    /// <summary>Eine beliebige ausgehende Halbkante an diesem Vertex, oder <c>-1</c>, falls der Vertex an keiner teilnehmenden Surface beteiligt ist.</summary>
    public int VertexHalfEdge(int vertex) => _vertexFirstHalfEdge[vertex];

    /// <summary>Ergebnis eines einzelnen <see cref="TryBuild"/>-Aufrufs, zur Akkumulation in <see cref="Diagnostics"/>.</summary>
    public readonly record struct BuildStats(
        int TotalHalfEdges, int RingsBuilt,
        int BoundaryHalfEdges, int NonManifoldEdges);

    /// <summary>
    /// Baut die Halbkantenstruktur aus den bereits geheilten <see cref="SurfaceContour.Edges"/> der
    /// teilnehmenden Surfaces auf (an derselben Stelle wie das heutige <c>TryBuildAdjacency</c> in
    /// <c>BuildingPartSolid.Orientation.cs</c> — rein additiv, ohne dessen Ergebnis zu beeinflussen).
    /// Da alle Punkte bereits global dedupliziert und kollinear synchronisiert sind, ist die
    /// Twin-Zuordnung ein exakter Index-Vergleich (kein Toleranzabgleich mehr nötig). Jede Kante mit
    /// genau 2 Ownern wird als Twin-Paar verknüpft, UNABHÄNGIG davon, ob beide Owner sie in
    /// absolut gleicher oder entgegengesetzter Richtung führen (siehe <see cref="RequiresFlip"/>) —
    /// die Richtung allein ist kein Fehlersignal.
    /// </summary>
    public static bool TryBuild(BuildingPartSolid solid, BitSet participants, out HalfEdgeMesh? mesh, out BuildStats stats)
    {
        var m = new HalfEdgeMesh();
        int surfaceCount = solid.SurfaceCount;
        m._surfaceRingOffset = new int[surfaceCount + 1];
        var ringStarts = new List<int>();

        for (int s = 0; s < surfaceCount; s++)
        {
            m._surfaceRingOffset[s] = ringStarts.Count;
            if (!participants.Contains(s))
                continue;

            var edges = solid.SurfaceContours[s].Edges;
            if (edges.Count == 0)
                continue;

            var nextLookup = new Dictionary<int, int>(edges.Count);
            foreach (var edge in edges)
                nextLookup[edge.Source] = edge.Target;

            int ringId = 0;
            while (nextLookup.Count > 0)
            {
                var enumerator = nextLookup.Keys.GetEnumerator();
                enumerator.MoveNext();
                int startNode = enumerator.Current;
                enumerator.Dispose();

                int currentNode = startNode;
                int firstHalfEdge = -1, prevHalfEdge = -1;
                do
                {
                    if (!nextLookup.Remove(currentNode, out int nextNode))
                    {
                        // Offene Kette statt geschlossenem Ring — bei einer bereits als gültig
                        // durchlaufenen SurfaceContour nicht erwartet; sauber abbrechen statt zu werfen.
                        mesh = null;
                        stats = default;
                        return false;
                    }

                    int halfEdge = m._origin.Count;
                    m._origin.Add(currentNode);
                    m._next.Add(-1); // unten gepatcht, sobald die nächste Halbkante feststeht
                    m._twin.Add(-1);
                    m._surface.Add(s);
                    m._ring.Add(ringId);

                    if (prevHalfEdge >= 0)
                        m._next[prevHalfEdge] = halfEdge;
                    else
                        firstHalfEdge = halfEdge;

                    prevHalfEdge = halfEdge;
                    currentNode = nextNode;
                } while (currentNode != startNode);

                m._next[prevHalfEdge] = firstHalfEdge;
                ringStarts.Add(firstHalfEdge);
                ringId++;
            }
        }
        m._surfaceRingOffset[surfaceCount] = ringStarts.Count;
        m._ringStartHalfEdge = [.. ringStarts];

        // Twin-Zuordnung über das ungerichtete Vertex-Paar jeder Halbkante, mit VOLLSTÄNDIGER
        // Owner-Liste (anders als TryBuildAdjacency, das beim dritten Eintrag abbricht).
        var keyToHalfEdges = new Dictionary<(int, int), List<int>>(m._origin.Count);
        for (int he = 0; he < m._origin.Count; he++)
        {
            int a = m._origin[he];
            int b = m._origin[m._next[he]];
            var key = a < b ? (a, b) : (b, a);
            if (!keyToHalfEdges.TryGetValue(key, out var list))
            {
                list = new List<int>(2);
                keyToHalfEdges[key] = list;
            }
            list.Add(he);
        }

        int boundary = 0, nonManifold = 0;
        foreach (var halfEdges in keyToHalfEdges.Values)
        {
            if (halfEdges.Count == 1)
            {
                boundary++;
                continue;
            }
            if (halfEdges.Count >= 3)
            {
                // Echter Non-Manifold-Fund (>=3 Owner derselben Kante) — bleibt unverpaart
                // (Twin=-1), analog zum heutigen NonManifoldConflicts-Fall.
                nonManifold++;
                continue;
            }

            // Genau 2 Owner: IMMER als Twin verknüpfen, unabhängig von der Richtung (siehe
            // RequiresFlip-Doku — Richtung allein ist kein Fehlersignal).
            int he0 = halfEdges[0];
            int he1 = halfEdges[1];
            m._twin[he0] = he1;
            m._twin[he1] = he0;
        }

        m._vertexFirstHalfEdge = new int[solid.VertexCount];
        Array.Fill(m._vertexFirstHalfEdge, -1);
        for (int he = 0; he < m._origin.Count; he++)
        {
            int v = m._origin[he];
            if (m._vertexFirstHalfEdge[v] < 0)
                m._vertexFirstHalfEdge[v] = he;
        }

        mesh = m;
        stats = new BuildStats(m._origin.Count, ringStarts.Count, boundary, nonManifold);
        return true;
    }

    /// <summary>
    /// Unabhängige Gegenprobe zu <c>BuildingPartSolid.TryPropagateOrientation</c>: BFS über die
    /// Surface-Adjazenz (aus Twin-Paaren abgeleitet), Paritätspropagation exakt wie dort
    /// (<c>flipOf[current] ^ RequiresFlip(he)</c>), aber komplett unabhängig auf dieser neuen
    /// Struktur berechnet — rein zur Verifikation, dass die Halbkantenstruktur dieselben
    /// Orientierungs-Widersprüche findet wie die bestehende, produktive Implementierung. Beeinflusst
    /// nichts an der eigentlichen Heilung; nur für <see cref="Diagnostics"/> genutzt.
    /// </summary>
    public bool TryValidateOrientationParity(BitSet participants, int rootSurface, out int conflictA, out int conflictB)
    {
        conflictA = -1;
        conflictB = -1;
        int surfaceCount = _surfaceRingOffset.Length - 1;
        var flipOf = new bool[surfaceCount];
        var visited = new BitSet();
        var remaining = participants.Clone();
        var queue = new Queue<int>(participants.Count);

        while (remaining.Any)
        {
            int root = remaining.Contains(rootSurface) ? rootSurface : 0;
            if (!remaining.Contains(root))
                remaining.TryGetFirst(out root);

            flipOf[root] = false;
            visited.Add(root);
            remaining.Remove(root);
            queue.Enqueue(root);

            while (queue.TryDequeue(out int current))
            {
                for (int ringIdx = 0; ringIdx < RingCount(current); ringIdx++)
                {
                    int start = RingStart(current, ringIdx);
                    int he = start;
                    do
                    {
                        int twin = _twin[he];
                        if (twin >= 0)
                        {
                            int neighbor = _surface[twin];
                            bool expectedFlip = flipOf[current] ^ RequiresFlip(he);
                            if (visited.Contains(neighbor))
                            {
                                if (flipOf[neighbor] != expectedFlip)
                                {
                                    conflictA = current;
                                    conflictB = neighbor;
                                    return false;
                                }
                            }
                            else
                            {
                                flipOf[neighbor] = expectedFlip;
                                visited.Add(neighbor);
                                remaining.Remove(neighbor);
                                queue.Enqueue(neighbor);
                            }
                        }
                        he = _next[he];
                    } while (he != start);
                }
            }
        }

        return true;
    }

#if DEBUG
    /// <summary>Batch-Diagnose über alle <see cref="TryBuild"/>-Aufrufe eines Laufs (Verifikations-Fundament, siehe Plan).</summary>
    public static class Diagnostics
    {
        public static int PartsBuilt;
        public static int TotalHalfEdges;
        public static int RingsBuilt;
        public static int BoundaryHalfEdges;
        public static int NonManifoldEdges;
        public static int ParityConflicts;

        public static void Accumulate(BuildStats stats)
        {
            PartsBuilt++;
            TotalHalfEdges += stats.TotalHalfEdges;
            RingsBuilt += stats.RingsBuilt;
            BoundaryHalfEdges += stats.BoundaryHalfEdges;
            NonManifoldEdges += stats.NonManifoldEdges;
        }

        public static void PrintSummary()
        {
            Console.WriteLine("=== HalfEdgeMesh Diagnostics ===");
            Console.WriteLine($"  Parts aufgebaut: {PartsBuilt}");
            Console.WriteLine($"  Halbkanten gesamt: {TotalHalfEdges}, Ringe gesamt: {RingsBuilt}");
            Console.WriteLine($"  Rand-/Lückenkanten (1 Owner): {BoundaryHalfEdges}");
            Console.WriteLine($"  Non-Manifold-Kanten (>=3 Owner): {NonManifoldEdges}");
            Console.WriteLine($"  Paritätskonflikte (unabhängige BFS-Gegenprobe zu TryPropagateOrientation): {ParityConflicts}");
        }
    }
#endif
}

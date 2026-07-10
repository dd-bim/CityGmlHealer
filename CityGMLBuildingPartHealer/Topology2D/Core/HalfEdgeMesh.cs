using CityGmlGeometry;

using System.Buffers;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Bidirektionale, array-basierte Halbkantenstruktur über alle an einer Heilung teilnehmenden
/// Surfaces eines <see cref="BuildingPartSolid"/>. Seit Design Break M4 die produktive Grundlage
/// der Adjazenz-/Orientierungsphase in <c>BuildingPartSolid.Orientation.cs</c>
/// (<see cref="TryPropagateOrientation"/> ersetzt die frühere dictionary-basierte
/// <c>TryBuildAdjacency</c>/<c>TryPropagateOrientation</c>-Pipeline vollständig).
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
    /// hinweg (<see cref="TryPropagateOrientation"/>) entscheidet, ob ein echter
    /// Orientierungskonflikt vorliegt.
    /// </summary>
    public bool RequiresFlip(int halfEdge) => _origin[halfEdge] == _origin[_twin[halfEdge]];

    public int RingCount(int surface) => _surfaceRingOffset[surface + 1] - _surfaceRingOffset[surface];

    /// <summary>Liefert eine Halbkante, von der aus der <paramref name="ringIndex"/>-te Ring dieser Surface (0 = zuerst gefunden) über <see cref="Next"/> vollständig ablaufbar ist.</summary>
    public int RingStart(int surface, int ringIndex) => _ringStartHalfEdge[_surfaceRingOffset[surface] + ringIndex];

    /// <summary>Eine beliebige ausgehende Halbkante an diesem Vertex, oder <c>-1</c>, falls der Vertex an keiner teilnehmenden Surface beteiligt ist.</summary>
    public int VertexHalfEdge(int vertex) => _vertexFirstHalfEdge[vertex];

    /// <summary>
    /// Extrahiert die Ring-Punktfolgen einer Surface als globale Punktindizes, im selben Format wie
    /// <see cref="SurfaceBuilder.RawSurfaceData"/> (flache Punktfolge + Ring-Offsets mit führender 0)
    /// — der produktive Feed für <see cref="SurfaceBuilder.TryRepairSurface"/> im Design-Break:
    /// die Reparatur erhält damit die konformen, Duplikat-kollabierten Mesh-Ringe statt der
    /// surface-lokal vereinfachten Rohringe. Liefert <c>false</c>, wenn die Surface keinen einzigen
    /// Ring im Mesh hat (alle Rohringe degeneriert-kollabiert).
    /// </summary>
    public bool TryGetSurfaceRings(int surface, out List<int> globalIndices, out List<int> ringOffsets)
    {
        int ringCount = RingCount(surface);
        if (ringCount == 0)
        {
            globalIndices = [];
            ringOffsets = [];
            return false;
        }

        globalIndices = new List<int>(ringCount * 4);
        ringOffsets = new List<int>(ringCount + 1) { 0 };
        for (int r = 0; r < ringCount; r++)
        {
            int start = RingStart(surface, r);
            int he = start;
            do
            {
                globalIndices.Add(_origin[he]);
                he = _next[he];
            } while (he != start);
            ringOffsets.Add(globalIndices.Count);
        }
        return true;
    }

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

            // Mehr-Werte-Map statt einfachem Dictionary: ein Vertex kann innerhalb DIESER EINEN
            // Kontur mehr als eine ausgehende Kante haben — ein Pinch-Vertex ("Hub"), an dem sich
            // zwei sonst getrennte Randschleifen derselben Surface in einem Punkt berühren (z. B.
            // ein Dachdetail, das die Trägerfläche nur an ihren Eckpunkten berührt). Ein einfaches
            // Dictionary (Source→Target) würde die zweite Kante beim Aufbau STILLSCHWEIGEND
            // überschreiben (empirisch bestätigt: 22 von 26 DDn-Regressionen bei der ersten
            // Migrationsfassung).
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

            int ringId = 0;

            if (hubs != null)
            {
                // Jede Hub-Kante muss zu einer eigenen, eindeutig zum Hub zurückführenden Schleife
                // gehören (Zwischenknoten mit genau einer ausgehenden Kante) — exakt das Muster von
                // TrySeparatePinchLoopsPass, hier innerhalb einer einzelnen Kontur statt über die
                // Restkanten des ganzen Solids. Kreuzt eine Schleife einen ANDEREN, noch
                // unbehandelten Hub, oder bricht die Kette ab, ist die Kontur zu komplex für dieses
                // Fundament — Sicherheitsnetz: sauberer Fehlschlag statt falsch zu raten (in DDn
                // bislang nie beobachtet, alle gefundenen Hubs waren einzeln und eindeutig auflösbar).
                foreach (int hub in hubs)
                {
                    if (!outgoing.TryGetValue(hub, out var targets))
                        continue; // von einem vorherigen Hub bereits mit aufgelöst
                    var ringsForHub = new List<List<int>>(targets.Count);
                    foreach (int target in targets)
                    {
                        if (!TryTraceSurfaceLoop(hub, target, outgoing, out var ringVertices))
                        {
                            mesh = null;
                            stats = default;
                            return false;
                        }
                        ringsForHub.Add(ringVertices);
                    }
                    outgoing.Remove(hub);

                    foreach (var ringVertices in ringsForHub)
                    {
                        BuildRing(m, s, ringId++, ringVertices, ringStarts);
                    }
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
                    {
                        // Offene Kette statt geschlossenem Ring — bei einer bereits als gültig
                        // durchlaufenen SurfaceContour nicht erwartet; sauber abbrechen statt zu werfen.
                        mesh = null;
                        stats = default;
                        return false;
                    }
                    currentNode = targets[0];
                    ringVertices.Add(currentNode);
                } while (currentNode != startNode);

                BuildRing(m, s, ringId++, ringVertices, ringStarts);
            }
        }
        m._surfaceRingOffset[surfaceCount] = ringStarts.Count;
        m._ringStartHalfEdge = [.. ringStarts];

        var (boundary, nonManifold) = m.AssignTwinsAndVertexRefs(solid.VertexCount);

        mesh = m;
        stats = new BuildStats(m._origin.Count, ringStarts.Count, boundary, nonManifold);
        return true;
    }

    /// <summary>
    /// Verfolgt, für einen Pinch-Hub innerhalb einer einzelnen Kontur (<see cref="TryBuild"/>), eine
    /// seiner ausgehenden Kanten (<paramref name="hub"/>→<paramref name="firstTarget"/>) als
    /// eigenständige Schleife zurück zum Hub — Zwischenknoten dürfen dabei nur genau eine
    /// ausgehende Kante haben (sonst ein weiterer, hier noch unbehandelter Hub: mehrdeutig, Abbruch).
    /// Entfernt bei Erfolg alle Zwischenknoten aus <paramref name="outgoing"/> (verbraucht); der Hub
    /// selbst bleibt unangetastet (der Aufrufer entfernt ihn erst, nachdem ALLE seine Kanten
    /// aufgelöst wurden). Liefert die Vertexfolge inklusive Hub am Anfang UND Ende (Ringschluss).
    /// </summary>
    private static bool TryTraceSurfaceLoop(int hub, int firstTarget, Dictionary<int, List<int>> outgoing, out List<int> ringVertices)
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

    /// <summary>Baut aus einer bereits validierten, geschlossenen Vertexfolge (Hub/Start am Anfang UND Ende) die Halbkanten eines Rings auf.</summary>
    private static void BuildRing(HalfEdgeMesh m, int surface, int ringId, List<int> ringVertices, List<int> ringStarts)
    {
        int count = ringVertices.Count - 1; // letzter Eintrag wiederholt den ersten (Ringschluss)
        int firstHalfEdge = m._origin.Count;
        for (int i = 0; i < count; i++)
        {
            int halfEdge = m._origin.Count;
            m._origin.Add(ringVertices[i]);
            m._next.Add(i == count - 1 ? firstHalfEdge : halfEdge + 1);
            m._twin.Add(-1);
            m._surface.Add(surface);
            m._ring.Add(ringId);
        }
        ringStarts.Add(firstHalfEdge);
    }

    /// <summary>Ergebnis eines einzelnen <see cref="TryBuildFromRawRings"/>-Aufrufs, zur Akkumulation in <see cref="RawMeshDiagnostics"/>.</summary>
    public readonly record struct RawBuildStats(
        int TotalHalfEdges, int RingsBuilt,
        int BoundaryHalfEdges, int NonManifoldEdges, int DegenerateRingsSkipped,
        int TJunctionSplits);

    /// <summary>
    /// Baut die Halbkantenstruktur direkt aus den ROHRING-Punktfolgen aller Surfaces auf (globale
    /// Dedup-Indizes aus <see cref="SurfaceBuilder.TryCollectRawSurface"/>, VOR jeder Surface-lokalen
    /// Reparatur) — seit dem Design-Break-Schritt 2 die PRODUKTIVE, verbindliche Quelle der
    /// Surface-Randfolgen: <see cref="TryGetSurfaceRings"/> liefert die konformen Ringe an
    /// <see cref="SurfaceBuilder.TryRepairSurface"/>. Anders als <see cref="TryBuild"/> (arbeitet
    /// auf bereits reparierten, garantiert sauberen <see cref="SurfaceContour"/>-Konturen) können
    /// Rohringe aufeinanderfolgende gleiche Punkte enthalten (Duplikate nach Dedup, vor jeder
    /// 2D-Bereinigung) — diese werden vor dem Ring-Aufbau kollabiert; bleiben dabei weniger als 3
    /// unterschiedliche Punkte übrig, wird der Ring übersprungen
    /// (<see cref="RawBuildStats.DegenerateRingsSkipped"/>), nicht als Fehler behandelt. Die
    /// Twin-Zuordnung ist ein exakter Index-Vergleich (keine Toleranzsuche nötig — die globale,
    /// transitive Deduplizierung matcht koinzidente Eckpunkte bereits über Surface-Grenzen hinweg);
    /// echte T-Junctions (ein Punkt einer Fläche liegt auf der KANTE einer anderen, nicht auf einem
    /// Vertex) werden nach der ersten Twin-Zuordnung per <see cref="ResolveTJunctions"/> aufgelöst
    /// (Splits ausschließlich auf UNVERPAARTEN Kanten — verpaarte Topologie ist unantastbar,
    /// wodurch die D2/D7-Fehlerklasse konstruktionsbedingt ausgeschlossen ist).
    /// </summary>
    internal static bool TryBuildFromRawRings(
        IReadOnlyList<SurfaceBuilder.RawSurfaceData?> rawSurfaceData,
        ReadOnlySpan<Vector256<double>> points,
        in Precision precision,
        out HalfEdgeMesh mesh,
        out RawBuildStats stats)
    {
        int vertexCount = points.Length;
        var m = new HalfEdgeMesh();
        int surfaceCount = rawSurfaceData.Count;
        m._surfaceRingOffset = new int[surfaceCount + 1];
        var ringStarts = new List<int>();
        int degenerateRingsSkipped = 0;

        for (int s = 0; s < surfaceCount; s++)
        {
            m._surfaceRingOffset[s] = ringStarts.Count;
            if (rawSurfaceData[s] is not { } data)
                continue;

            var globalIndices = data.GlobalIndices;
            var ringOffsets = data.RingOffsets;
            int ringId = 0;

            // Ein einziger, wiederverwendeter ArrayPool-Puffer für alle Ringe dieser Surface statt
            // stackalloc in der Schleife (stackalloc würde sich über die Iterationen hinweg
            // akkumulieren, statt pro Durchlauf freigegeben zu werden — bei vielen Ringen/Surfaces
            // ein Stack-Risiko).
            int[] cleanedBuffer = ArrayPool<int>.Shared.Rent(Math.Max(1, data.Vertices3d.Count));
            try
            {
                for (int r = 0; r < ringOffsets.Count - 1; r++)
                {
                    int start = ringOffsets[r];
                    int end = ringOffsets[r + 1];

                    // Aufeinanderfolgende gleiche Punkte (inkl. Ring-Wrap-Naht) kollabieren —
                    // Rohringe sind, anders als reparierte Konturen, nicht garantiert frei davon.
                    int cleanedCount = 0;
                    for (int k = start; k < end; k++)
                    {
                        int v = globalIndices[k];
                        if (cleanedCount == 0 || cleanedBuffer[cleanedCount - 1] != v)
                            cleanedBuffer[cleanedCount++] = v;
                    }
                    if (cleanedCount >= 2 && cleanedBuffer[cleanedCount - 1] == cleanedBuffer[0])
                        cleanedCount--;

                    if (cleanedCount < 3)
                    {
                        degenerateRingsSkipped++;
                        continue;
                    }

                    int firstHalfEdge = m._origin.Count;
                    for (int k = 0; k < cleanedCount; k++)
                    {
                        int halfEdge = m._origin.Count;
                        m._origin.Add(cleanedBuffer[k]);
                        m._next.Add(k == cleanedCount - 1 ? firstHalfEdge : halfEdge + 1);
                        m._twin.Add(-1);
                        m._surface.Add(s);
                        m._ring.Add(ringId);
                    }
                    ringStarts.Add(firstHalfEdge);
                    ringId++;
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(cleanedBuffer);
            }
        }
        m._surfaceRingOffset[surfaceCount] = ringStarts.Count;
        m._ringStartHalfEdge = [.. ringStarts];

        var (boundary, nonManifold) = m.AssignTwinsAndVertexRefs(vertexCount);

        // T-Junction-Auflösung (M2): unverpaarte Kanten an kollinear auf ihnen liegenden
        // Endpunkten ANDERER unverpaarter Kanten splitten (nur existierende globale Punkte, keine
        // neuen), danach Twins komplett neu zuordnen. Verpaarte Kanten werden nie angefasst.
        int tJunctionSplits = m.ResolveTJunctions(points, precision);
        if (tJunctionSplits > 0)
        {
            for (int he = 0; he < m._twin.Count; he++)
                m._twin[he] = -1;
            (boundary, nonManifold) = m.AssignTwinsAndVertexRefs(vertexCount);
        }

        mesh = m;
        stats = new RawBuildStats(m._origin.Count, ringStarts.Count, boundary, nonManifold, degenerateRingsSkipped, tJunctionSplits);
        return true;
    }

    /// <summary>
    /// Löst T-Junctions auf: eine unverpaarte Halbkante (Segment A→B), auf der Endpunkte ANDERER
    /// unverpaarter Halbkanten (fremde Surface) innerhalb <see cref="Precision.PointThreshold"/>
    /// kollinear liegen, wird an diesen (bereits existierenden, global deduplizierten) Punkten
    /// gesplittet — der strukturelle Ersatz für den Kern von <c>SynchronizeCollinearPoints</c>,
    /// aber ausschließlich auf unverpaarten Kanten: verpaarte Topologie ist unantastbar, die
    /// D2/D7-Fehlerklasse (Punkt wandert in eine unbeteiligte Fläche) ist damit
    /// konstruktionsbedingt ausgeschlossen. Kandidaten-Endpunkte werden VOR allen Splits als
    /// Snapshot eingesammelt (Splits verändern nur die gerade bearbeitete Kante und hängen neue
    /// Halbkanten an — nie fremde). O(u²) über die unverpaarten Kanten eines Parts ist
    /// unkritisch (DDn: ~1.700 im gesamten Datensatz). Liefert die Anzahl eingefügter Splits.
    /// </summary>
    private int ResolveTJunctions(ReadOnlySpan<Vector256<double>> points, in Precision precision)
    {
        var unpaired = new List<int>();
        for (int he = 0; he < _twin.Count; he++)
        {
            if (_twin[he] < 0)
                unpaired.Add(he);
        }
        if (unpaired.Count < 2)
            return 0;

        // Kandidaten-Snapshot: Endpunkte aller unverpaarten Halbkanten mit ihrer Surface.
        var candidates = new List<(int Vertex, int Surface)>(unpaired.Count * 2);
        var seen = new HashSet<(int, int)>(unpaired.Count * 2);
        foreach (int he in unpaired)
        {
            int s = _surface[he];
            int a = _origin[he];
            int b = _origin[_next[he]];
            if (seen.Add((a, s))) candidates.Add((a, s));
            if (seen.Add((b, s))) candidates.Add((b, s));
        }

        double thresholdSq = precision.PointThresholdSquared;
        int splits = 0;
        var splitPoints = new List<(double T, int Vertex)>(4);

        foreach (int he in unpaired)
        {
            int surface = _surface[he];
            int a = _origin[he];
            int b = _origin[_next[he]];
            var pa = points[a];
            var pb = points[b];
            var ab = pb - pa;
            double abSq = Vector256.Dot(ab, ab);
            if (abSq < 1e-20)
                continue;

            splitPoints.Clear();
            foreach (var (v, candSurface) in candidates)
            {
                if (candSurface == surface || v == a || v == b)
                    continue;

                var ap = points[v] - pa;
                var cross = ap.CrossProduct(ab);
                if (Vector256.Dot(cross, cross) > thresholdSq * abSq)
                    continue; // nicht kollinear genug

                double dot = Vector256.Dot(ap, ab);
                if (dot <= 0d || dot >= abSq)
                    continue; // außerhalb des Segments

                // Endpunkt-Margen: zu nah an A oder B würde einen degenerierten Sliver erzeugen.
                if (Vector256.Dot(ap, ap) <= thresholdSq)
                    continue;
                var bp = points[v] - pb;
                if (Vector256.Dot(bp, bp) <= thresholdSq)
                    continue;

                double t = dot / abSq;
                bool duplicate = false;
                foreach (var (_, existing) in splitPoints)
                {
                    if (existing == v) { duplicate = true; break; }
                }
                if (!duplicate)
                    splitPoints.Add((t, v));
            }

            if (splitPoints.Count == 0)
                continue;

            splitPoints.Sort((x, y) => x.T.CompareTo(y.T));

            // he behält den Ursprung A und wird zum ersten Teilstück; für jeden weiteren
            // Splitpunkt wird eine neue Halbkante angehängt und in die _next-Kette eingehängt.
            int tail = _next[he];
            int ring = _ring[he];
            int prev = he;
            foreach (var (_, v) in splitPoints)
            {
                int newHe = _origin.Count;
                _origin.Add(v);
                _next.Add(-1);
                _twin.Add(-1);
                _surface.Add(surface);
                _ring.Add(ring);
                _next[prev] = newHe;
                prev = newHe;
                splits++;
            }
            _next[prev] = tail;
        }

        return splits;
    }

    /// <summary>
    /// Gemeinsamer Abschluss für <see cref="TryBuild"/> und <see cref="TryBuildFromRawRings"/>,
    /// nachdem <c>_origin</c>/<c>_next</c>/<c>_surface</c>/<c>_ring</c> vollständig befüllt sind:
    /// Twin-Zuordnung über das ungerichtete Vertex-Paar jeder Halbkante, mit VOLLSTÄNDIGER
    /// Owner-Liste (anders als <c>TryBuildAdjacency</c>, das beim dritten Eintrag abbricht), plus
    /// <see cref="_vertexFirstHalfEdge"/>.
    /// </summary>
    private (int Boundary, int NonManifold) AssignTwinsAndVertexRefs(int vertexCount)
    {
        var keyToHalfEdges = new Dictionary<(int, int), List<int>>(_origin.Count);
        for (int he = 0; he < _origin.Count; he++)
        {
            int a = _origin[he];
            int b = _origin[_next[he]];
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
            _twin[he0] = he1;
            _twin[he1] = he0;
        }

        _vertexFirstHalfEdge = new int[vertexCount];
        Array.Fill(_vertexFirstHalfEdge, -1);
        for (int he = 0; he < _origin.Count; he++)
        {
            int v = _origin[he];
            if (_vertexFirstHalfEdge[v] < 0)
                _vertexFirstHalfEdge[v] = he;
        }

        return (boundary, nonManifold);
    }

    /// <summary>
    /// Design Break M4: produktive BFS-Paritätspropagation direkt auf der Halbkantenstruktur —
    /// ersetzt die frühere dictionary-basierte <c>BuildingPartSolid.TryPropagateOrientation</c>
    /// (dort war dies zuvor nur eine unabhängige, rein diagnostische Gegenprobe, siehe Historie).
    /// BFS über die Surface-Adjazenz (aus Twin-Paaren abgeleitet), Root-Wahl pro Zusammenhangs-
    /// komponente exakt wie im ersetzten Code: bevorzugt eine noch unbesuchte Ground-Fläche, sonst
    /// eine beliebige verbleibende. Liefert bei Erfolg <paramref name="flipOf"/> — der Aufrufer
    /// wendet die Spiegelung an (<c>SurfaceContour.InvertedOrientation</c>/<c>IPlane.Flipped</c>),
    /// diese Klasse kennt <c>SurfaceContours</c>/<c>SurfacePlanes</c> nicht. Bei einem
    /// Paritätswiderspruch (<paramref name="conflictA"/>/<paramref name="conflictB"/> direkt
    /// benachbart, unterschiedliche Pfade fordern widersprüchliche Orientierung) <c>false</c>.
    /// </summary>
    public bool TryPropagateOrientation(BitSet participants, BitSet grounds, out bool[] flipOf, out int conflictA, out int conflictB)
    {
        conflictA = -1;
        conflictB = -1;
        int surfaceCount = _surfaceRingOffset.Length - 1;
        flipOf = new bool[surfaceCount];
        var visited = new BitSet();
        var remaining = participants.Clone();
        var queue = new Queue<int>(participants.Count);

        while (remaining.Any)
        {
            var groundSeeds = grounds.Intersect(remaining);
            if (!groundSeeds.TryGetFirst(out int root))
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
    /// <summary>
    /// Batch-Diagnose über alle <see cref="TryBuild"/>-Aufrufe eines Laufs — seit Design Break M4
    /// misst dies den PRODUKTIVEN Adjazenz-Aufbau in <c>BuildingPartSolid.FindHolesAndOrientSurfaces</c>
    /// (Paritätskonflikte selbst zählt weiterhin <c>BuildingPartSolid.Diagnostics.PropagationConflict</c>,
    /// da nur der Aufrufer conflictA/conflictB in SurfaceErrors ummünzt).
    /// </summary>
    public static class Diagnostics
    {
        public static int PartsBuilt;
        public static int TotalHalfEdges;
        public static int RingsBuilt;
        public static int BoundaryHalfEdges;
        public static int NonManifoldEdges;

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
        }
    }

    /// <summary>
    /// Batch-Diagnose über alle <see cref="TryBuildFromRawRings"/>-Aufrufe eines Laufs — bewusst
    /// getrennt von <see cref="Diagnostics"/> (arbeitet auf dem reparierten Mesh), um die beiden
    /// Momentaufnahmen (roh vs. repariert) nicht zu vermischen. Rand-/Lückenkanten liegen hier
    /// erwartungsgemäß höher als bei <see cref="Diagnostics"/>, da T-Junctions auf Rohebene noch
    /// nicht aufgelöst sind (siehe Design-Break-Plan).
    /// </summary>
    public static class RawMeshDiagnostics
    {
        public static int PartsBuilt;
        public static int TotalHalfEdges;
        public static int RingsBuilt;
        public static int BoundaryHalfEdges;
        public static int NonManifoldEdges;
        public static int DegenerateRingsSkipped;
        public static int TJunctionSplits;

        public static void Accumulate(RawBuildStats stats)
        {
            PartsBuilt++;
            TotalHalfEdges += stats.TotalHalfEdges;
            RingsBuilt += stats.RingsBuilt;
            BoundaryHalfEdges += stats.BoundaryHalfEdges;
            NonManifoldEdges += stats.NonManifoldEdges;
            DegenerateRingsSkipped += stats.DegenerateRingsSkipped;
            TJunctionSplits += stats.TJunctionSplits;
        }

        public static void PrintSummary()
        {
            Console.WriteLine("=== HalfEdgeMesh.RawMeshDiagnostics (Rohring-Mesh vor Reparatur) ===");
            Console.WriteLine($"  Parts aufgebaut: {PartsBuilt}");
            Console.WriteLine($"  Halbkanten gesamt: {TotalHalfEdges}, Ringe gesamt: {RingsBuilt}");
            Console.WriteLine($"  Rand-/Lückenkanten (1 Owner, nach T-Junction-Auflösung): {BoundaryHalfEdges}");
            Console.WriteLine($"  Non-Manifold-Kanten (>=3 Owner): {NonManifoldEdges}");
            Console.WriteLine($"  Übersprungene degenerierte Rohringe (<3 Punkte nach Duplikat-Kollaps): {DegenerateRingsSkipped}");
            Console.WriteLine($"  T-Junction-Splits (M2): {TJunctionSplits}");
        }
    }
#endif
}

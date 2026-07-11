using CityGmlGeometry;

using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Represents a surface boundary contour.
/// </summary>
public sealed class SurfaceContour
{
    private static readonly SurfaceContour _empty = new();
    public static SurfaceContour Empty => _empty;

    public BitSet PointIndices { get; private set; }

    public HashSet<OrientedEdge> Edges { get; private set; }

    public double Area { get; private set; }

    /// <summary>
    /// Für jeden per <see cref="AddCollinearPoints"/> nachträglich (aus einer anderen Fläche)
    /// eingefügten Punkt: die ursprüngliche, nicht-synthetische Kante (normalisiert, kleinerer Index
    /// zuerst) dieser Kontur, auf der er liegt — bei Ketten mehrerer Einfügungen auf derselben Kante
    /// wird transitiv die jeweils älteste (nicht-synthetische) Ursprungskante weitergereicht, nicht
    /// die zuletzt gesplittete Zwischenkante. Ermöglicht <c>TryResolveRedundantSyntheticEdge</c>
    /// (<c>BuildingPartSolid.Orientation.cs</c>) zu erkennen, ob eine Non-Manifold-Kante bei einem
    /// Owner nur durch überschüssige Kollinearpunkt-Propagation entstanden ist (dessen Ursprungskante
    /// weicht dann von der der übrigen, echten Owner ab).
    /// </summary>
    public Dictionary<int, (int A, int B)> SyntheticPointOrigins { get; private set; }

    public SurfaceContour()
    {
        PointIndices = new BitSet();
        Edges = [];
        Area = 0;
        SyntheticPointOrigins = [];
    }

    public SurfaceContour(BitSet pointIndices, HashSet<OrientedEdge> edges, double area)
    {
        PointIndices = pointIndices;
        Edges = edges ?? throw new ArgumentNullException(nameof(edges));
        Area = area;
        SyntheticPointOrigins = [];
    }

    public SurfaceContour(HashSet<OrientedEdge> edges, double area)
    {
        PointIndices = new BitSet();
        foreach (var edge in edges)
        {
            PointIndices.Add(edge.Source);
        }
        Edges = edges;
        Area = area;
        SyntheticPointOrigins = [];
    }

    /// <summary>
    /// Ersetzt <see cref="Edges"/>/<see cref="PointIndices"/> in-place (Objektidentität bleibt
    /// erhalten, <see cref="Area"/>/<see cref="SyntheticPointOrigins"/> unangetastet) — für Aufrufer,
    /// die die Ringtopologie aus einer anderen Quelle (z. B. einem <see cref="GlobalTriangleMesh"/> nach
    /// einer dortigen Mutation, Design Break „Vollständige Halbkantenumstellung" Schritt N3)
    /// zurückschreiben, ohne die private-set-Beschränkung der beiden Properties zu umgehen.
    /// </summary>
    public void ReplaceTopology(BitSet pointIndices, HashSet<OrientedEdge> edges)
    {
        PointIndices = pointIndices;
        Edges = edges;
    }

    public bool IsInValid => PointIndices.Count < 3 || Edges.Count < 3;

    public bool IsTriangle => PointIndices.Count == 3;

    public bool IsConnected(in SurfaceContour other) => PointIndices.Overlaps(other.PointIndices);

    /// <summary>
    /// Reverses the orientation of all edges.
    /// </summary>
    public SurfaceContour InvertedOrientation()
    {
        var invertedEdges = new HashSet<OrientedEdge>(Edges.Count);
        foreach (var edge in Edges)
        {
            invertedEdges.Add(edge.Flipped);
        }
        var invertedPointIndices = PointIndices;
        return new SurfaceContour(invertedPointIndices, invertedEdges, Area)
        {
            // Kantenrichtung dreht sich, die Ursprungs-Zuordnung je Punkt bleibt unverändert gültig.
            SyntheticPointOrigins = SyntheticPointOrigins
        };
    }

    public bool AddCollinearPoints(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points3d,
        BitSet candidateVertices)
    {
        bool added = false;
        foreach (var pi in candidateVertices)
        {
            if (PointIndices.Contains(pi))
                continue;
            var p = points3d[pi];
            foreach (var edge in Edges)
            {
                var src = points3d[edge.Source];
                var tgt = points3d[edge.Target];
                if (p.IsCollinearBetween(precision, src, tgt))
                {
                    // Ursprungskante für pi festhalten: liegt bereits einer der beiden Endpunkte der
                    // gerade gesplitteten Kante selbst auf einer fremden Ursprungskante (Kette
                    // mehrerer Einfügungen), diese weiterreichen statt der Zwischenkante — sonst ist
                    // die gerade gesplittete Kante selbst die (nicht-synthetische) Ursprungskante.
                    if (!SyntheticPointOrigins.TryGetValue(edge.Source, out var origin)
                        && !SyntheticPointOrigins.TryGetValue(edge.Target, out origin))
                    {
                        origin = edge.Source < edge.Target ? (edge.Source, edge.Target) : (edge.Target, edge.Source);
                    }
                    SyntheticPointOrigins[pi] = origin;

                    PointIndices.Add(pi);
                    SplitEdge(edge, pi);
                    added = true;
                    break;
                }
            }
        }
        return added;
    }

    /// <summary>
    /// Splits an edge at a point index.
    /// </summary>
    public bool SplitEdge(OrientedEdge oldEdge, int splitPointIdx)
    {
        if (!Edges.Remove(oldEdge))
            return false;
        PointIndices.Add(splitPointIdx);

        var newEdge1 = new OrientedEdge { Source = oldEdge.Source, Target = splitPointIdx };
        var newEdge2 = new OrientedEdge { Source = splitPointIdx, Target = oldEdge.Target };
        return Edges.Add(newEdge1) && Edges.Add(newEdge2);
    }

    /// <summary>
    /// Macht das Einfügen eines per <see cref="AddCollinearPoints"/> nachträglich übernommenen Punktes
    /// wieder rückgängig: verschmilzt seine beiden aktuell anliegenden Kanten wieder zu einer und
    /// entfernt ihn aus <see cref="PointIndices"/>/<see cref="SyntheticPointOrigins"/>. Für
    /// <c>TryResolveRedundantSyntheticEdge</c> (<c>BuildingPartSolid.Orientation.cs</c>): löst eine
    /// Non-Manifold-Kante auf, die nur entstand, weil dieser Punkt hier überschüssig propagiert wurde.
    /// Liefert <c>false</c>, wenn der Punkt nicht (mehr) synthetisch ist oder nicht genau einen
    /// eingehenden und einen ausgehenden Kantenpartner hat (z. B. weil er zwischenzeitlich anderweitig
    /// verändert wurde) — dann bleibt die Kontur unangetastet.
    /// </summary>
    public bool TryRevertSyntheticPoint(int pointIndex)
    {
        if (!SyntheticPointOrigins.ContainsKey(pointIndex))
            return false;

        if (!TryRemovePointCore(pointIndex))
            return false;

        SyntheticPointOrigins.Remove(pointIndex);
        return true;
    }

    /// <summary>
    /// Entfernt einen beliebigen Grad-2-Punkt aus der Kontur (verschmilzt seine beiden anliegenden
    /// Kanten zu einer) — anders als <see cref="TryRevertSyntheticPoint"/> unabhängig davon, ob der
    /// Punkt synthetisch eingefügt wurde. Für <c>TryCollapseShortPinchEdges</c>
    /// (<c>BuildingPartSolid.Orientation.cs</c>): kollabiert eine kurze Non-Manifold-Kante (typisch
    /// Digitalisierungsrauschen an einer Gebäudeecke) auf einen einzigen, kanonischen Punkt. Liefert
    /// <c>false</c>, wenn der Punkt nicht genau einen eingehenden und einen ausgehenden Kantenpartner
    /// hat — dann bleibt die Kontur unangetastet.
    /// </summary>
    public bool TryRemovePoint(int pointIndex) => TryRemovePointCore(pointIndex);

    /// <summary>
    /// Teilt die Kante zwischen den Punkten <paramref name="a"/> und <paramref name="b"/> (in
    /// welcher Richtung auch immer diese Kontur sie führt) am neuen Punkt <paramref name="newIndex"/>
    /// auf — für den „durchlaufenden" Owner (typischerweise die Wand) in <c>TryResolveLongPinchEdges</c>
    /// (<c>BuildingPartSolid.Orientation.cs</c>), der BEIDE Teilstrecken behält: <c>a</c> und <c>b</c>
    /// bleiben eigene Punkte, <paramref name="newIndex"/> (der 3-Ebenen-Schnittpunkt) wird als
    /// Zwischenpunkt eingefügt. Liefert <c>false</c>, wenn diese Kontur weder <c>(a,b)</c> noch
    /// <c>(b,a)</c> als Kante führt — dann bleibt sie unangetastet.
    /// </summary>
    public bool TrySplitEdgeAt(int a, int b, int newIndex)
    {
        bool forward;
        if (Edges.Contains(new OrientedEdge(a, b)))
        {
            forward = true;
        }
        else if (Edges.Contains(new OrientedEdge(b, a)))
        {
            forward = false;
        }
        else
        {
            return false;
        }

        Edges.Remove(forward ? new OrientedEdge(a, b) : new OrientedEdge(b, a));
        if (forward)
        {
            Edges.Add(new OrientedEdge(a, newIndex));
            Edges.Add(new OrientedEdge(newIndex, b));
        }
        else
        {
            Edges.Add(new OrientedEdge(b, newIndex));
            Edges.Add(new OrientedEdge(newIndex, a));
        }
        PointIndices.Add(newIndex);
        return true;
    }

    /// <summary>
    /// Ersetzt JEDES Vorkommen von <paramref name="oldIndex"/> in dieser Kontur (alle anliegenden
    /// Kanten, <see cref="PointIndices"/>) durch <paramref name="newIndex"/> — für den „a-seitigen"
    /// bzw. „b-seitigen" Owner in <c>TryResolveLongPinchEdges</c>: anders als beim durchlaufenden
    /// Owner (<see cref="TrySplitEdgeAt"/>) reicht hier ein reiner Kanten-Split NICHT aus, da die
    /// jeweils andere, an <paramref name="oldIndex"/> anschließende Kante sonst an der alten
    /// Vertex-ID hängen bliebe (hängender/inkonsistenter Rand) — die vollständige Umbenennung
    /// verschiebt auch diese Nachbarkante korrekt auf den neuen Punkt. Liefert <c>false</c>, wenn
    /// <paramref name="oldIndex"/> in dieser Kontur nicht vorkommt.
    /// </summary>
    public bool TryRenamePoint(int oldIndex, int newIndex)
    {
        if (!PointIndices.Contains(oldIndex))
            return false;

        var updatedEdges = new HashSet<OrientedEdge>(Edges.Count);
        foreach (var edge in Edges)
        {
            int src = edge.Source == oldIndex ? newIndex : edge.Source;
            int tgt = edge.Target == oldIndex ? newIndex : edge.Target;
            updatedEdges.Add(new OrientedEdge(src, tgt));
        }
        Edges = updatedEdges;
        PointIndices.Remove(oldIndex);
        PointIndices.Add(newIndex);
        return true;
    }

    /// <summary>
    /// Prüft ohne Mutation, ob <see cref="TryRemovePoint"/> für diesen Punkt gelingen würde (genau
    /// ein eingehender und ein ausgehender Kantenpartner). Für Aufrufer, die erst bei ALLEN
    /// beteiligten Konturen die Machbarkeit sicherstellen müssen, bevor irgendeine Mutation
    /// committet wird (z. B. <c>TryCollapseShortPinchEdges</c>).
    /// </summary>
    public bool CanRemovePoint(int pointIndex) => TryFindIncidentEdges(pointIndex, out _, out _);

    private bool TryRemovePointCore(int pointIndex)
    {
        if (!TryFindIncidentEdges(pointIndex, out var incoming, out var outgoing))
            return false;

        Edges.Remove(incoming);
        Edges.Remove(outgoing);
        Edges.Add(new OrientedEdge(incoming.Source, outgoing.Target));
        PointIndices.Remove(pointIndex);
        return true;
    }

    /// <summary>
    /// Sucht die (genau) eine eingehende und eine ausgehende Kante an <paramref name="pointIndex"/>.
    /// Liefert <c>false</c> bei Grad ≠ 2 (mehr als eine eingehende/ausgehende Kante oder keine) —
    /// der Punkt ist dann kein einfacher Randpunkt (z. B. eine Verzweigung), sicher zu entfernen.
    /// </summary>
    private bool TryFindIncidentEdges(int pointIndex, out OrientedEdge incoming, out OrientedEdge outgoing)
    {
        incoming = default;
        outgoing = default;
        bool hasIncoming = false, hasOutgoing = false;
        foreach (var edge in Edges)
        {
            if (edge.Target == pointIndex)
            {
                if (hasIncoming) return false;
                incoming = edge;
                hasIncoming = true;
            }
            if (edge.Source == pointIndex)
            {
                if (hasOutgoing) return false;
                outgoing = edge;
                hasOutgoing = true;
            }
        }
        return hasIncoming && hasOutgoing;
    }

    public SurfaceContour Merge(in Precision precision, ReadOnlySpan<Vector256<double>> points, SurfaceContour other)
    {
        var mergedEdges = new HashSet<OrientedEdge>(Edges.Count + other.Edges.Count);
        var edgeLengths = new List<double>();
        var edgeIndices = new List<int>();
        SplitEdges(precision, points, mergedEdges, Edges, other.PointIndices, edgeLengths, edgeIndices);
        SplitEdges(precision, points, mergedEdges, other.Edges, PointIndices, edgeLengths, edgeIndices);
        var mergedPointIndices = PointIndices.Union(other.PointIndices);
        return new SurfaceContour(mergedPointIndices, mergedEdges, Area + other.Area);
    }

    private static void SplitEdges(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points3d,
        HashSet<OrientedEdge> mergedEdges,
        HashSet<OrientedEdge> inputEdges,
        BitSet candidateVertices,
        List<double> edgeLengths, List<int> edgeIndices)
    {
        foreach (var edge in inputEdges)
        {
            var src = points3d[edge.Source];
            var tgt = points3d[edge.Target];
            var ab = tgt - src;
            var abSq = Vector256.Dot(ab, ab);
            edgeLengths.Clear();
            edgeIndices.Clear();
            foreach (var pIdx in candidateVertices)
            {
                if (pIdx == edge.Source || pIdx == edge.Target)
                {
                    continue;
                }
                var ap = points3d[pIdx] - src;
                if (IsCollinearBetween(precision, ap, ab, abSq, out double dot))
                {
                    edgeLengths.Add(dot);
                    edgeIndices.Add(pIdx);
                }
            }
            if (edgeLengths.Count == 0)
            {
                mergedEdges.Add(edge);
                continue;
            }
            if (edgeLengths.Count > 1)
            {
                var lengths = CollectionsMarshal.AsSpan(edgeLengths);
                var indices = CollectionsMarshal.AsSpan(edgeIndices);
                lengths.Sort(indices);
            }
            mergedEdges.Add(new(edge.Source, edgeIndices[0]));
            mergedEdges.Add(new(edgeIndices[^1], edge.Target));
            for (int j = 1; j < edgeIndices.Count; j++)
            {
                mergedEdges.Add(new(edgeIndices[j - 1], edgeIndices[j]));
            }
        }
    }

    private static bool IsCollinearBetween(in Precision precision, Vector256<double> ap, Vector256<double> ab, double abSq, out double dot)
    {
        var cross = ap.CrossProduct(ab);
        double crossSq = Vector256.Dot(cross, cross);
        if (crossSq > precision.PointThresholdSquared * abSq)
        {
            dot = default;
            return false;
        }

        dot = Vector256.Dot(ap, ab);
        return dot > 0d && dot < abSq;
    }

    /// <summary>
    /// Baut eine Hub-sichere (siehe <see cref="RingBuilder"/>) Ring-Array-Struktur aus <see cref="Edges"/>
    /// — additives Fundament (Design Break „SurfaceContour-Neugestaltung", Schritt S1), noch ohne
    /// produktiven Aufrufer. Im Unterschied zu <see cref="GetSurfacePolygon"/>s eigenem, flachen
    /// <c>Dictionary&lt;int,int&gt;</c>-Ringwalk (dort kann ein Hub-Vertex — Out-Degree &gt; 1
    /// innerhalb dieser Kontur — eine Kante stillschweigend überschreiben) verwendet diese Methode
    /// dieselbe Hub-Erkennung wie <see cref="GlobalTriangleMesh.TryBuild"/> (M4).
    /// </summary>
    public bool TryBuildRingArrays(out int[] origin, out int[] next, out int[] ringStart)
        => RingBuilder.TryBuildRings(Edges, out origin, out next, out ringStart);

    /// <summary>
    /// Reconstructs ordered rings from the stored contour edges. Nutzt seit Design Break
    /// „SurfaceContour-Neugestaltung" Schritt S2 <see cref="TryBuildRingArrays"/> (Hub-sicher, siehe
    /// <see cref="RingBuilder"/>) statt eines eigenen, flachen Ringwalks — S1 hat auf ganz DDn
    /// nachgewiesen, dass beide Ansätze inhaltlich identische Ringe liefern (919.459/919.459
    /// Vergleiche ohne Abweichung), diese Konsolidierung ist daher eine reine Vereinheitlichung ohne
    /// erwarteten Verhaltensunterschied.
    /// </summary>
    public bool GetSurfacePolygon(ReadOnlySpan<Vector256<double>> points3d, Vector256<double> normal,
        out int[] ringPointIndices, out int[] ringOffsets)
    {
        if (!TryBuildRingArrays(out var origin, out var next, out var ringStart))
        {
            ringPointIndices = [];
            ringOffsets = [];
            return false;
        }

        ringPointIndices = new int[origin.Length];
        var offsetsList = new List<int>(ringStart.Length + 1);
        int currentIndex = 0;
        foreach (int start in ringStart)
        {
            offsetsList.Add(currentIndex);
            int he = start;
            do
            {
                ringPointIndices[currentIndex++] = origin[he];
                he = next[he];
            } while (he != start);
        }
        offsetsList.Add(currentIndex);

        var offsetsSpan = CollectionsMarshal.AsSpan(offsetsList);
        if (!OrderRingsWithExteriorFirst(ringPointIndices, offsetsSpan, points3d, normal))
        {
            ringPointIndices = [];
            ringOffsets = [];
            return false;
        }
        ringOffsets = offsetsSpan.ToArray();
        return true;
    }

    public static readonly Vector256<double> SignFlipSecond = Vector256.Create(0L, 0x8000000000000000L, 0L, 0L).AsDouble();

    public static bool OrderRingsWithExteriorFirst(
        Span<int> rings,
        Span<int> offsets,
        ReadOnlySpan<Vector256<double>> points3d,
        Vector256<double> normal)
    {
        if (offsets.Length < 2 || rings.Length < 3) return false;
        if (offsets.Length == 2) return true;

        double nx = Math.Abs(normal.GetElement(0));
        double ny = Math.Abs(normal.GetElement(1));
        double nz = Math.Abs(normal.GetElement(2));

        Vector256<long> selectMask;
        Vector256<long> shuffleMask = Vector256.Create(1, 0, 2, 3);
        double normalSign;

        if (nz >= nx && nz >= ny)
        {
            selectMask = Vector256.Create(0, 1, 3, 3);
            normalSign = Math.Sign(normal.GetElement(2));
        }
        else if (ny >= nx)
        {
            selectMask = Vector256.Create(2, 0, 3, 3);
            normalSign = Math.Sign(normal.GetElement(1));
        }
        else
        {
            selectMask = Vector256.Create(1, 2, 3, 3);
            normalSign = Math.Sign(normal.GetElement(0));
        }

        int exteriorRingIndex = -1;

        for (int r = 1; r < offsets.Length; r++)
        {
            int start = offsets[r - 1];
            int end = offsets[r];
            ReadOnlySpan<int> ringIndices = rings[start..end];

            double area = 0.0;
            if (ringIndices.Length < 3) return false;

            Vector256<double> pCurrent = points3d[ringIndices[^1]];
            Vector256<double> a = Vector256.Shuffle(pCurrent, selectMask);

            for (int i = 0; i < ringIndices.Length; i++)
            {
                Vector256<double> pNext = points3d[ringIndices[i]];
                Vector256<double> b = Vector256.Shuffle(pNext, selectMask);
                Vector256<double> bShuffled = Vector256.Shuffle(b, shuffleMask);
                Vector256<double> products = a * bShuffled;
                Vector256<double> preparedForSum = products ^ SignFlipSecond;
                area += Vector256.Sum(preparedForSum);
                a = b;
            }
            if (area * normalSign > 0.0)
            {
                exteriorRingIndex = r - 1;
                break;
            }
        }

        if (exteriorRingIndex > 0)
        {
            int extStart = offsets[exteriorRingIndex];
            int extEnd = offsets[exteriorRingIndex + 1];
            int extCount = extEnd - extStart;
            int[] temp = ArrayPool<int>.Shared.Rent(rings.Length);
            var tempSpan = temp.AsSpan(0, rings.Length);
            rings.CopyTo(tempSpan);
            tempSpan[extStart..extEnd].CopyTo(rings[..extCount]);
            tempSpan[..extStart].CopyTo(rings[(extCount)..(extCount + extStart)]);
            if (extEnd < rings.Length)
            {
                tempSpan[extEnd..].CopyTo(rings[(extCount + extStart)..]);
            }
            for (int i = 0; i < exteriorRingIndex; i++)
            {
                offsets[i] += extCount;
            }
            offsets[..exteriorRingIndex].CopyTo(tempSpan);
            offsets[0] = 0;
            tempSpan[..exteriorRingIndex].CopyTo(offsets[1..]);
            ArrayPool<int>.Shared.Return(temp);
        }

        return true;
    }
}

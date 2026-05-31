using CityGmlGeometry;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace CityGMLBuildingPartHealer.Topology2D;

public sealed class SurfaceContour
{
    private static readonly SurfaceContour _empty = new();
    public static SurfaceContour Empty => _empty;

    public BitSet128 PointIndices { get; private set; }

    public HashSet<OrientedEdge> Edges { get; private set; }

    public SurfaceContour()
    {
        PointIndices = default;
        Edges = [];
    }

    public SurfaceContour(in BitSet128 pointIndices, HashSet<OrientedEdge> edges)
    {
        PointIndices = pointIndices;
        Edges = edges ?? throw new ArgumentNullException(nameof(edges));
    }

    public SurfaceContour(HashSet<OrientedEdge> edges)
    {
        PointIndices = new BitSet128();
        foreach (var edge in edges)
        {
            PointIndices.Add(edge.Source); // since all Edges should be closed, target is not neccessary
        }
        Edges = edges;
    }

    public bool IsInValid => PointIndices.Count < 3 || Edges.Count < 3;

    public bool IsTriangle => PointIndices.Count == 3;

    public bool IsConnected(in SurfaceContour other) => PointIndices.Overlaps(other.PointIndices);

    public void UpdateIndices(ReadOnlySpan<int> indexMapping)
    {
        var updatedEdges = new HashSet<OrientedEdge>(Edges.Count);
        foreach (var edge in Edges)
        {
            int newSource = indexMapping[edge.Source];
            int newTarget = indexMapping[edge.Target];
            updatedEdges.Add(new OrientedEdge(newSource, newTarget));
        }
        Edges = updatedEdges;
        var updatedPointIndices = new BitSet128();
        foreach (int pIdx in PointIndices)
        {
            updatedPointIndices.Add(indexMapping[pIdx]);
        }
        PointIndices = updatedPointIndices;
    }

    /// <summary>
    /// Kehrt die Orientierung aller Kanten um.
    /// </summary>
    public SurfaceContour InvertedOrientation()
    {
        var invertedEdges = new HashSet<OrientedEdge>(Edges.Count);
        foreach (var edge in Edges)
        {
            invertedEdges.Add(edge.Flipped);
        }
        var invertedPointIndices = PointIndices;
        return new SurfaceContour(invertedPointIndices, invertedEdges);
    }

    public bool AddCollinearPoints(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points3d,
        in BitSet128 candidateVertices)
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
                if(p.IsCollinearBetween(precision, src, tgt))
                {
                    PointIndices.Add(pi);
                    SplitEdge(edge, pi);
                    added = true;
                    break; // Punkt gehört nur zu einer Kante
                }
            }
        }
        return added;
    }

    /// <summary>
    /// Teilt eine Kante an einem Point-Index auf.
    /// </summary>
    public bool SplitEdge(OrientedEdge oldEdge, int splitPointIdx)
    {
        if(!Edges.Remove(oldEdge))
            return false; // Kante nicht gefunden
        PointIndices.Add(splitPointIdx);

        var newEdge1 = new OrientedEdge { Source = oldEdge.Source, Target = splitPointIdx };
        var newEdge2 = new OrientedEdge { Source = splitPointIdx, Target = oldEdge.Target };
        return Edges.Add(newEdge1) && Edges.Add(newEdge2);
    }

    public SurfaceContour Merge(in Precision precision, ReadOnlySpan<Vector256<double>> points, SurfaceContour other)
    {
        var mergedEdges = new HashSet<OrientedEdge>(Edges.Count + other.Edges.Count);
        var edgeLengths = new List<double>(); // Temporäre Liste für die Längen der Kanten, die aufgeteilt werden sollen
        var edgeIndices = new List<int>(); // Temporäre Liste für die Indizes der Punkte, die auf den Kanten liegen und aufgeteilt werden sollen
        SplitEdges(precision, points, mergedEdges, Edges, other.PointIndices, edgeLengths, edgeIndices);
        SplitEdges(precision, points, mergedEdges, other.Edges, PointIndices, edgeLengths, edgeIndices);
        var mergedPointIndices = PointIndices.Union(other.PointIndices);
        return new SurfaceContour(mergedPointIndices, mergedEdges);
    }

    private static void SplitEdges(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points3d,
        HashSet<OrientedEdge> mergedEdges,
        HashSet<OrientedEdge> inputEdges,
        in BitSet128 candidateVertices,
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
            // Nicht auf der Linie
            dot = default;
            return false;
        }

        dot = Vector256.Dot(ap, ab);
        return dot > 0d && dot < abSq;
    }

    public bool GetSurfacePolygon(ReadOnlySpan<Vector256<double>> points3d, Vector256<double> normal, 
        out int[] ringPointIndices, out int[] ringOffsets)
    {
        if (Edges == null || Edges.Count == 0)
        {
            ringPointIndices = [];
            ringOffsets = [];
            return false;
        }

        // 1. Map für schnellen O(1) Zugriff aufbauen (Source -> Target)
        var nextLookup = new Dictionary<int, int>(PointIndices.Count);
        foreach (var edge in Edges)
        {
            nextLookup[edge.Source] = edge.Target;
        }

        // Ergebnis-Strukturen vorallokieren
        ringPointIndices = new int[Edges.Count];
        var offsetsList = new List<int>();

        int currentIndex = 0;

        // 2. Ringe verfolgen, bis alle Kanten aufgebraucht sind
        while (nextLookup.Count > 0)
        {
            // Startpunkt des aktuellen Rings bestimmen
            var enumerator = nextLookup.Keys.GetEnumerator();
            enumerator.MoveNext();
            int startNode = enumerator.Current;
            enumerator.Dispose();

            // Neuen Offset registrieren
            offsetsList.Add(currentIndex);

            int currentNode = startNode;
            do
            {
                ringPointIndices[currentIndex++] = currentNode;

                // Nächsten Knoten holen und aus der Map entfernen, um ihn als "besucht" zu markieren
                if (nextLookup.Remove(currentNode, out int nextNode))
                {
                    currentNode = nextNode;
                }
                else
                {
                    ringPointIndices = [];
                    ringOffsets = [];
                    return false;
                }

            } while (currentNode != startNode); // Schleife schließt sich, wenn wir wieder am Start sind
        }
        offsetsList.Add(currentIndex); // End-Offset für die letzte Ring
        var offsetsSpan = CollectionsMarshal.AsSpan(offsetsList);
        if(!OrderRingsWithExteriorFirst(ringPointIndices, offsetsSpan, points3d, normal))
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
        if(offsets.Length == 2) return true;

        // 1. Dominante Achse der Normale bestimmen
        double nx = Math.Abs(normal.GetElement(0));
        double ny = Math.Abs(normal.GetElement(1));
        double nz = Math.Abs(normal.GetElement(2));

        // SIMD-Masken vorbereiten basierend auf [X, Y, Z, W] Indizes: X=0, Y=1, Z=2, W=3
        Vector256<long> selectMask;
        Vector256<long> shuffleMask = Vector256.Create(1, 0, 2, 3); // Tauscht immer Index 0 und 1
        double normalSign;

        if (nz >= nx && nz >= ny)
        {
            // Z ist dominant -> Nutze X (0) und Y (1)
            selectMask = Vector256.Create(0, 1, 3, 3);
            normalSign = Math.Sign(normal.GetElement(2));
        }
        else if (ny >= nx)
        {
            // Y ist dominant -> Nutze X (0) und Z (2)
            selectMask = Vector256.Create(2, 0, 3, 3);
            normalSign = Math.Sign(normal.GetElement(1));
        }
        else
        {
            // X ist dominant -> Nutze Y (1) und Z (2)
            selectMask = Vector256.Create(1, 2, 3, 3);
            normalSign = Math.Sign(normal.GetElement(0));
        }

        int exteriorRingIndex = -1;

        // 2. Flächen der Ringe prüfen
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
                a = b; // Der nächste Punkt wird zum aktuellen Punkt
            }
            // Exterior ist CCW -> Positive Fläche
            if (area * normalSign > 0.0)
            {
                exteriorRingIndex = r - 1;
                break; // Gefunden! Da es nur einen Exterior-Ring gibt, können wir abbrechen.
            }
        }

        // 3. Wenn der Exterior-Ring nicht bereits der erste ist, Arrays umsortieren
        if (exteriorRingIndex > 0)
        {
            int extStart = offsets[exteriorRingIndex];
            int extEnd = offsets[exteriorRingIndex + 1];
            int extCount = extEnd - extStart;
            int[] temp = ArrayPool<int>.Shared.Rent(rings.Length);
            var tempSpan = temp.AsSpan(0, rings.Length);
            rings.CopyTo(tempSpan);
            tempSpan[extStart..extEnd].CopyTo(rings[..extCount]);
            tempSpan[..extStart].CopyTo(rings[extCount..(extCount + extStart)]);
            if (extEnd < rings.Length)
            {
                tempSpan[extEnd..].CopyTo(rings[(extCount + extStart)..]);
            }
            // Offsets in der Liste anpassen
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

using System.Buffers;
using System.Runtime.CompilerServices;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Setzt übrig gebliebene, nicht direkt gematchte Randkanten eines <c>BuildingPart</c>
/// (aus <c>BuildingPartSolid.FindHolesAndOrientSurfaces</c>) zu geschlossenen Ringen zusammen.
/// "Sicher" bedeutet hier: nur Ringe, die eindeutig ohne Mehrdeutigkeit rekonstruierbar sind
/// (jeder durchlaufene Vertex hat höchstens einen ein- und einen ausgehenden Kandidaten) werden
/// extrahiert; an nicht-mannigfaltigen Verzweigungspunkten bleiben die betroffenen Kanten bewusst
/// unangetastet im <c>edges</c>-Dictionary zurück, statt eine möglicherweise falsche Ringzuordnung zu raten.
/// </summary>
public static class RingFinder
{
    private const int StackAllocThreshold = 64;

    private readonly record struct EdgeInfo(OrientedEdge Edge, int SurfaceIndex, int OriginalPosition);

    private struct VertexCounts
    {
        public int Vertex;
        public int InCount;
        public int OutCount;
    }

    /// <summary>
    /// Extrahiert alle eindeutig sicheren Ringe aus <paramref name="edges"/> (werden dort
    /// entfernt) und liefert sie in Umlaufreihenfolge zurück. Liefert <c>false</c>, wenn ein
    /// Vertex Grad 1 oder ungeraden Grad hat (topologisch inkonsistent, kein gültiger
    /// Randkanten-Graph) — nicht, wenn schlicht Kanten übrig bleiben, das ist normal bei
    /// nicht-mannigfaltigen Verzweigungen und wird über <paramref name="edges"/> signalisiert.
    /// </summary>
    public static bool TryExtractSafeRings(Dictionary<OrientedEdge, int> edges, out List<List<(int Vertex, int SurfaceIndex)>> safeRings)
    {
        safeRings = [];
        int count = edges.Count;
        if (count == 0) return true;

        // 'count' ist die Anzahl übrig gebliebener Randkanten über den GESAMTEN BuildingPart
        // (alle Surfaces zusammen) und damit nicht wie einzelne Polygone auf ~280 begrenzt.
        // Ab StackAllocThreshold wird deshalb auf ArrayPool statt stackalloc umgeschaltet,
        // um bei pathologisch vielen offenen Kanten keinen (nicht abfangbaren) Stacküberlauf
        // zu riskieren.
        EdgeInfo[]? pooledEdges = null;
        VertexCounts[]? pooledVertexMap = null;
        bool[]? pooledExtractedMask = null;
        bool[]? pooledTempMask = null;

        int vertexMapCapacity = count * 2;

        Span<EdgeInfo> edgeSpan = count <= StackAllocThreshold
            ? stackalloc EdgeInfo[count]
            : (pooledEdges = ArrayPool<EdgeInfo>.Shared.Rent(count));
        Span<VertexCounts> vertexMap = vertexMapCapacity <= StackAllocThreshold
            ? stackalloc VertexCounts[vertexMapCapacity]
            : (pooledVertexMap = ArrayPool<VertexCounts>.Shared.Rent(vertexMapCapacity));
        Span<bool> extractedMask = count <= StackAllocThreshold
            ? stackalloc bool[count]
            : (pooledExtractedMask = ArrayPool<bool>.Shared.Rent(count));
        Span<bool> tempMask = count <= StackAllocThreshold
            ? stackalloc bool[count]
            : (pooledTempMask = ArrayPool<bool>.Shared.Rent(count));

        try
        {
            // ArrayPool-Arrays sind nicht garantiert genullt (im Gegensatz zu stackalloc);
            // beide Masken werden monoton befüllt bzw. pro Durchlauf zurückgesetzt und müssen
            // daher hier explizit auf false starten.
            extractedMask[..count].Clear();
            tempMask[..count].Clear();

            int idx = 0;
            foreach (var kvp in edges)
            {
                edgeSpan[idx] = new EdgeInfo(kvp.Key, kvp.Value, idx);
                idx++;
            }

            int uniqueVertexCount = 0;

            for (int i = 0; i < count; i++)
            {
                OrientedEdge edge = edgeSpan[i].Edge;
                int srcIdx = FindOrAddVertex(vertexMap, ref uniqueVertexCount, edge.Source);
                vertexMap[srcIdx].OutCount++;

                int tgtIdx = FindOrAddVertex(vertexMap, ref uniqueVertexCount, edge.Target);
                vertexMap[tgtIdx].InCount++;
            }

            for (int i = 0; i < uniqueVertexCount; i++)
            {
                int totalDegree = vertexMap[i].InCount + vertexMap[i].OutCount;
                if (totalDegree == 1 || (totalDegree & 1) != 0)
                {
                    return false;
                }
            }

            // Vertex -> ausgehende Halbkante (Halbkanten-`Next`-Idiom): auf einem "sicheren" Pfad
            // (Out-Grad 1) ist dies ohnehin die einzige Fortsetzung, liefert also dasselbe Ergebnis
            // wie die vormalige lineare "erster Treffer"-Suche (erster Array-Treffer gewinnt bei
            // TryAdd ebenso), nur ohne den O(count²)-Scan.
            var firstOutgoingBySource = new Dictionary<int, int>(count);
            for (int i = 0; i < count; i++)
            {
                firstOutgoingBySource.TryAdd(edgeSpan[i].Edge.Source, i);
            }

            int FindOutgoing(int fromVertex)
                => firstOutgoingBySource.TryGetValue(fromVertex, out int idx) ? idx : -1;

            for (int i = 0; i < count; i++)
            {
                if (extractedMask[i]) continue;

                bool isPathSafe = true;
                int currentEdgeIdx = i;
                tempMask[..count].Clear();

                while (true)
                {
                    tempMask[currentEdgeIdx] = true;
                    OrientedEdge edge = edgeSpan[currentEdgeIdx].Edge;

                    int tgtVtxIdx = FindVertex(vertexMap, uniqueVertexCount, edge.Target);
                    ref var tgtVtx = ref vertexMap[tgtVtxIdx];

                    if (tgtVtx.InCount > 1 || tgtVtx.OutCount > 1)
                    {
                        isPathSafe = false;
                        break;
                    }

                    int nextEdgeIdx = FindOutgoing(edge.Target);

                    // Keine fortsetzende Kante gefunden (Ziel-Vertex ohne ausgehende Restkante):
                    // topologisch nicht sicher schließbar, statt mit ungültigem Index weiterzulaufen.
                    if (nextEdgeIdx < 0)
                    {
                        isPathSafe = false;
                        break;
                    }

                    if (tempMask[nextEdgeIdx]) break;
                    currentEdgeIdx = nextEdgeIdx;
                }

                if (isPathSafe)
                {
                    var currentRing = new List<(int Vertex, int SurfaceIndex)>();
                    currentEdgeIdx = i;

                    while (true)
                    {
                        extractedMask[currentEdgeIdx] = true;
                        var edgeInfo = edgeSpan[currentEdgeIdx];

                        currentRing.Add((edgeInfo.Edge.Source, edgeInfo.SurfaceIndex));

                        edges.Remove(edgeInfo.Edge);

                        int nextEdgeIdx = FindOutgoing(edgeInfo.Edge.Target);

                        if (nextEdgeIdx < 0 || extractedMask[nextEdgeIdx]) break;
                        currentEdgeIdx = nextEdgeIdx;
                    }

                    safeRings.Add(currentRing);
                }
            }

            return true;
        }
        finally
        {
            if (pooledEdges != null) ArrayPool<EdgeInfo>.Shared.Return(pooledEdges);
            if (pooledVertexMap != null) ArrayPool<VertexCounts>.Shared.Return(pooledVertexMap);
            if (pooledExtractedMask != null) ArrayPool<bool>.Shared.Return(pooledExtractedMask);
            if (pooledTempMask != null) ArrayPool<bool>.Shared.Return(pooledTempMask);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>Liefert den bestehenden Eintrag für <paramref name="vertex"/> oder legt einen neuen an (lineare Suche, für die hier üblichen kleinen Kantenmengen unkritisch).</summary>
    private static int FindOrAddVertex(Span<VertexCounts> map, ref int uniqueCount, int vertex)
    {
        for (int i = 0; i < uniqueCount; i++)
        {
            if (map[i].Vertex == vertex) return i;
        }
        map[uniqueCount] = new VertexCounts { Vertex = vertex };
        return uniqueCount++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>Sucht den Eintrag für <paramref name="vertex"/>, liefert -1 wenn nicht vorhanden.</summary>
    private static int FindVertex(ReadOnlySpan<VertexCounts> map, int uniqueCount, int vertex)
    {
        for (int i = 0; i < uniqueCount; i++)
        {
            if (map[i].Vertex == vertex) return i;
        }
        return -1;
    }
}

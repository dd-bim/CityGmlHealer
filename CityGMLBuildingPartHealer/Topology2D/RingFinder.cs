using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace CityGMLBuildingPartHealer.Topology2D;

public static class RingFinder
{
    private readonly record struct EdgeInfo(OrientedEdge Edge, int SurfaceIndex, int OriginalPosition);

    private struct VertexCounts
    {
        public int Vertex;
        public int InCount;
        public int OutCount;
    }

    // safeRings gibt nun eine Liste von Ringen zurück, wobei jeder Ring eine Liste aus (Vertex, SurfaceIndex) ist
    public static bool TryExtractSafeRings(Dictionary<OrientedEdge, int> edges, out List<List<(int Vertex, int SurfaceIndex)>> safeRings)
    {
        safeRings = [];
        int count = edges.Count;
        if (count == 0) return true;

        Span<EdgeInfo> edgeSpan = stackalloc EdgeInfo[count];
        int idx = 0;
        foreach (var kvp in edges)
        {
            edgeSpan[idx] = new EdgeInfo(kvp.Key, kvp.Value, idx);
            idx++;
        }

        Span<VertexCounts> vertexMap = stackalloc VertexCounts[count * 2];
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

        int extractedMask = 0;

        for (int i = 0; i < count; i++)
        {
            if ((extractedMask & (1 << i)) != 0) continue;

            bool isPathSafe = true;
            int currentEdgeIdx = i;
            int tempMask = 0;

            while (true)
            {
                tempMask |= (1 << currentEdgeIdx);
                OrientedEdge edge = edgeSpan[currentEdgeIdx].Edge;

                int tgtVtxIdx = FindVertex(vertexMap, uniqueVertexCount, edge.Target);
                ref var tgtVtx = ref vertexMap[tgtVtxIdx];

                if (tgtVtx.InCount > 1 || tgtVtx.OutCount > 1)
                {
                    isPathSafe = false;
                    break;
                }

                int nextEdgeIdx = -1;
                for (int j = 0; j < count; j++)
                {
                    if (edgeSpan[j].Edge.Source == edge.Target)
                    {
                        nextEdgeIdx = j;
                        break;
                    }
                }

                if ((tempMask & (1 << nextEdgeIdx)) != 0) break;
                currentEdgeIdx = nextEdgeIdx;
            }

            if (isPathSafe)
            {
                // Jedes Element im Ring hält jetzt (VertexIndex, SurfaceIndex)
                var currentRing = new List<(int Vertex, int SurfaceIndex)>();
                currentEdgeIdx = i;
                int finalTargetVertex = -1;

                while (true)
                {
                    extractedMask |= (1 << currentEdgeIdx);
                    var edgeInfo = edgeSpan[currentEdgeIdx];

                    // Füge den Startknoten (Source) und den Oberflächen-Index hinzu
                    currentRing.Add((edgeInfo.Edge.Source, edgeInfo.SurfaceIndex));

                    // Wir merken uns fortlaufend das Target, um am Ende den Ring zu schließen
                    finalTargetVertex = edgeInfo.Edge.Target;

                    // Aus dem originalen Dictionary löschen
                    edges.Remove(edgeInfo.Edge);

                    int nextEdgeIdx = -1;
                    for (int j = 0; j < count; j++)
                    {
                        if (edgeSpan[j].Edge.Source == edgeInfo.Edge.Target)
                        {
                            nextEdgeIdx = j;
                            break;
                        }
                    }

                    if ((extractedMask & (1 << nextEdgeIdx)) != 0) break;
                    currentEdgeIdx = nextEdgeIdx;
                }

                //// WICHTIG: Füge den allerletzten Zielknoten hinzu, um den Kreis geometrisch zu schließen.
                //// Da hier keine neue Kante mehr beginnt, setzen wir den SurfaceIndex auf -1 (oder einen passenden Standardwert).
                //currentRing.Add((finalTargetVertex, -1));

                safeRings.Add(currentRing);
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
    private static int FindVertex(ReadOnlySpan<VertexCounts> map, int uniqueCount, int vertex)
    {
        for (int i = 0; i < uniqueCount; i++)
        {
            if (map[i].Vertex == vertex) return i;
        }
        return -1;
    }
}
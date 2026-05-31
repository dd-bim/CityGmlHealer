using CityGmlElements.Errors;

using CityGmlGeometry;

using System.ComponentModel.Design;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;


public sealed partial class Partition
{
    public const double AreaRatioTolerance = 0.9; // Minimum ratio of largest component area to total area to consider it a valid main component

    public SurfaceError GetPolygonFaces(out List<Face> polygonFaces, bool doUnion = false)
    {
        var windingNumbers = ClassifyFaces();
#if false
        WriteSvg("debug_winding.svg", windingNumbers);
#endif
        var (neg, pos) = SplitByWindingNumber(windingNumbers);
        bool hasNegative = neg.Count > 0;
        bool hasPositive = pos.Count > 0;

        var surfaceError = SurfaceError.None;
        if (!(hasNegative || hasPositive) || (doUnion && hasPositive && hasNegative))
        {
            surfaceError = SurfaceError.InvalidTopology;
            goto Failure;
        }

        var components = new List<List<Face>>();
        if (hasNegative)
        {
            components.AddRange(GetComponents(neg));
        }
        int negCount = components.Count;
        if (hasPositive)
        {
            components.AddRange(GetComponents(pos));
        }

        if (components.Count != 1)
        {
            if (doUnion)
            {
                // Mehrere Komponenten deuten auf eine komplexe Fragmentierung hin, die wir nicht automatisch reparieren können
                surfaceError = SurfaceError.Decomposed;
                goto Failure;
            }

            double totalArea = Face.CombinedArea(components[0]);
            double maxArea = totalArea;
            int maxAreaIndex = 0;
            for (int i = 1; i < components.Count; i++)
            {
                double area = Face.CombinedArea(components[i]);
                totalArea += area;
                if (area > maxArea)
                {
                    maxArea = area;
                    maxAreaIndex = i;
                }
            }
            if (maxArea < totalArea * AreaRatioTolerance)
            {
                // Mehrere große Komponenten deuten auf eine komplexe Selbstüberschneidung hin, die wir nicht automatisch reparieren können
                surfaceError = SurfaceError.Decomposed;
                goto Failure;
            }
            components[0] = components[maxAreaIndex]; // Behalte nur die größte Komponente und ignoriere den Rest0
        }
        polygonFaces = components[0];
        if (polygonFaces.Count == 0)
        {
            surfaceError = SurfaceError.NoValidPolygons;
            goto Failure;
        }

        return surfaceError;
    Failure:
        polygonFaces = [];
        return surfaceError;
    }

    public bool GetInnerFaces(SubVertex boundaryVertex, List<Face> innerFaces)
    {
        innerFaces.Clear();
        Face? startFace = null;
        foreach (var she in boundaryVertex.IncidentSubHalfEdges)
        {
            if (she.IsFixed)
            {
                startFace = she.Face;
                break;
            }
            if (she.Twin.IsFixed)
            {
                startFace = she.Twin.Face;
                break;
            }
        }

        if (startFace is null || startFace == Exterior)
        {
            return false;
        }

        var visited = new BitSet128();

        var queue = _faceQueueCache;
        queue.Clear();

        visited.Add(startFace.Id);
        queue.Enqueue(startFace);
        innerFaces.Add(startFace);

        while (queue.TryDequeue(out var current))
        {
            if (IsTriangulation)
            {
                var she = current.Anchor;
                for (int i = 0; i < 3; i++)
                {
                    if (!(she.IsFixed || she.Twin.IsFixed))
                    {
                        var neighbor = she.Twin.Face;
                        if (neighbor == Exterior)
                        {
                            innerFaces.Clear();
                            return false;
                        }
                        if (visited.Add(neighbor.Id))
                        {
                            innerFaces.Add(neighbor);
                            queue.Enqueue(neighbor);
                        }
                    }
                    she = she.Next;
                }
            }
            else
            {
                foreach (var she in current.Boundary)
                {
                    if (she.IsFixed || she.Twin.IsFixed)
                    {
                        continue;
                    }

                    var neighbor = she.Twin.Face;
                    if (neighbor == Exterior)
                    {
                        innerFaces.Clear();
                        return false;
                    }
                    if (visited.Add(neighbor.Id))
                    {
                        innerFaces.Add(neighbor);
                        queue.Enqueue(neighbor);
                    }
                }
            }
        }

        return true;
    }

    private bool GetComponentRingsInternal(
        in Precision precision,
        in BitSet128 boundarySubHalfEdges,
        out List<int> ringOffsetsList,
        out List<int> ringSubVerticesList,
        out bool removedCollinear)
    {
        removedCollinear = false;
        int n = boundarySubHalfEdges.Count;
        ringOffsetsList = [0];
        ringSubVerticesList = new List<int>(n);
        var ringPoints = new Vector128<double>[n];
        while (boundarySubHalfEdges.TryGetFirst(out int startEdge))
        {
            var firstVertex = SubHalfEdges[startEdge].Origin;
            var currentEdge = startEdge;
            int startIndex = ringSubVerticesList.Count;
            // Trace complete ring by following boundary edges
            while (boundarySubHalfEdges.Remove(currentEdge))
            {
                var ce = SubHalfEdges[currentEdge];
                ringPoints[ringSubVerticesList.Count] = ce.Origin.Point;
                ringSubVerticesList.Add(ce.Origin.Id);
                if (ce.Destination == firstVertex)
                {
                    currentEdge = startEdge;
                    break;
                }

                // Find next boundary she, rotate ccw around destination vertex
                var breakEdge = ce.Twin;
                var nextEdge = breakEdge.Left;

                while (nextEdge != breakEdge)
                {
                    if (boundarySubHalfEdges.Contains(nextEdge.Id))
                    {
                        // Found next boundary she
                        break;
                    }
                    // Continue rotating around current vertex
                    nextEdge = nextEdge.Left;
                }

                // Check if we found a valid continuation
                if (nextEdge == breakEdge)
                {
                    // No boundary continuation found - malformed boundary
                    return false;
                }

                currentEdge = nextEdge.Id;
            }

            // Step 3: Validate and close ring
            if (ringSubVerticesList.Count - startIndex < 3 || startEdge != currentEdge)
            {
                // Degenerate ring - skip (should never happen with valid topology)
                return false;
            }
            ringOffsetsList.Add(ringSubVerticesList.Count);
        }
        if (ringSubVerticesList.Count != ringPoints.Length)
        {
            return false;
        }
        int extindex = -1;
        var pointsSpan = ringPoints.AsSpan();
        var verticesSpan = CollectionsMarshal.AsSpan(ringSubVerticesList);
        int write = 0;
        for (int i = 0; i < ringOffsetsList.Count - 1; i++)
        {
            int start = ringOffsetsList[i];
            int end = ringOffsetsList[i + 1];
            var source = pointsSpan[start..end];
            var sourceData = verticesSpan[start..end];
            var target = pointsSpan[write..(write + source.Length)];
            var targetData = verticesSpan[write..(write + source.Length)];
            VectorExtensions.CleanPolygonContourExact(precision, source, sourceData, target, targetData, out int finalCount, out double area2);
            if (area2 > 0)
            {
                if (extindex != -1)
                {
                    // Multiple exterior ringSubVertices - topologically invalid!
                    return false;
                }
                extindex = i;
            }
            if (finalCount < 3)
            {
                return false;
            }
            if (finalCount < end - start)
            {
                removedCollinear = true;
            }
            ringOffsetsList[i] = write;
            write += finalCount;
        }
        if (extindex < 0)
        {
            // No exterior ring found - topologically invalid!
            return false;
        }
        verticesSpan = verticesSpan[..write];
        ringOffsetsList[^1] = write;
        if (extindex > 0)
        {
            int extStart = ringOffsetsList[extindex];
            int extEnd = ringOffsetsList[extindex + 1];
            int extCount = extEnd - extStart;
            var tempSpan = new int[write].AsSpan(); // Nutzung als sicherer Zwischenspeicher
            verticesSpan.CopyTo(tempSpan);
            tempSpan[extStart..extEnd].CopyTo(verticesSpan[..extCount]);
            tempSpan[..extStart].CopyTo(verticesSpan[extCount..(extCount + extStart)]);
            if (extEnd < verticesSpan.Length)
            {
                tempSpan[extEnd..].CopyTo(verticesSpan[(extCount + extStart)..]);
            }
            // Offsets in der Liste anpassen
            for (int i = 0; i < extindex; i++)
            {
                ringOffsetsList[i] += extCount;
            }
            ringOffsetsList.RemoveRange(extindex, 2);
            ringOffsetsList.Insert(0, extCount);
            ringOffsetsList.Insert(0, 0);
        }
        ringSubVerticesList.RemoveRange(write, ringSubVerticesList.Count - write);
        return true;
    }

    public bool GetComponentRings(
        in Precision precision,
        in BitSet128 boundarySubHalfEdges,
        out BitSet128 subVertices,
        out OrientedEdge[] boundaryEdges,
        out bool removedCollinear,
        out bool hasNewVertices)
    {
        hasNewVertices = false;
        subVertices = new BitSet128();
        if (!GetComponentRingsInternal(precision, boundarySubHalfEdges,
            out var ringOffsets, out var ringPointIndices, out removedCollinear))
        {
            goto Failure;
        }
        boundaryEdges = new OrientedEdge[ringPointIndices.Count];
        var pointsSpan = CollectionsMarshal.AsSpan(ringPointIndices);
        for (int i = 0; i < ringOffsets.Count - 1; i++)
        {
            int start = ringOffsets[i];
            int end = ringOffsets[i + 1];
            subVertices.Add(pointsSpan[start]);
            for (int j = start + 1; j < end; j++)
            {
                int id = pointsSpan[j];
                if (SubHalfEdges[id].Origin.Vertex is null)
                    hasNewVertices = true;
                boundaryEdges[j - 1] = new OrientedEdge(pointsSpan[j - 1], id);
                subVertices.Add(id);
            }
            boundaryEdges[end - 1] = new OrientedEdge(pointsSpan[end - 1], pointsSpan[start]); // Close the ring
        }
        return true;
    Failure:
        boundaryEdges = [];
        return false;
    }


    public void GetFaceComponentBoundary(ReadOnlySpan<Face> faces, out BitSet128 boundarySubHalfEdges)
    {
        var faceSet = new BitSet128();
        for (var i = 0; i < faces.Length; i++)
        {
            var face = faces[i];
            faceSet.Add(face.Id);
        }

        // Step 1: Collect boundary edges (subHalfEdges)
        boundarySubHalfEdges = new BitSet128();

        if (IsTriangulation)
        {
            foreach (var face in faces)
            {
                SubHalfEdge she = face.Anchor, twin = she.Twin;
                if (!faceSet.Contains(twin.Face.Id))
                {
                    boundarySubHalfEdges.Add(she.Id);
                }
                she = she.Next; twin = she.Twin;
                if (!faceSet.Contains(twin.Face.Id))
                {
                    boundarySubHalfEdges.Add(she.Id);
                }
                she = she.Next; twin = she.Twin;
                if (!faceSet.Contains(twin.Face.Id))
                {
                    boundarySubHalfEdges.Add(she.Id);
                }
            }
        }
        else
        {
            foreach (var face in faces)
            {
                foreach (var she in face.Boundary)
                {
                    var twin = she.Twin;
                    if (!faceSet.Contains(twin.Face.Id))
                    {
                        boundarySubHalfEdges.Add(she.Id);
                    }
                }
            }
        }
    }

    private List<List<Face>> GetComponents(List<Face> allFaces)
    {
        var components = new List<List<Face>>();
        // Wir arbeiten auf einer Kopie, da wir Bits "abgrasen"
        var queue = _faceQueueCache;
        var remaining = new BitSet128();
        remaining.Clear();
        foreach (var face in allFaces) remaining.Add(face.Id);

        foreach (var seed in allFaces)
        {
            // Flood-Fill für eine zusammenhängende Insel
            if (!remaining.Remove(seed.Id)) continue; // Schon besucht
            var component = new List<Face>(8);
            queue.Clear();
            queue.Enqueue(seed);
            component.Add(seed);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var she in current.Boundary)
                {
                    var neighbor = she.Twin.Face;
                    // Wichtig: Hier ignorieren wir 'IsFixed', da wir 
                    // die innere Verbundenheit der Insel suchen!
                    if (remaining.Remove(neighbor.Id))
                    {
                        component.Add(neighbor);
                        queue.Enqueue(neighbor);
                    }
                }
            }
            components.Add(component);
        }
        return components;
    }

    private (List<Face> neg, List<Face> pos) SplitByWindingNumber(ReadOnlySpan<int> windingNumber)
    {
        var neg = new List<Face>(Faces.Count);
        var pos = new List<Face>(Faces.Count);
        for (int i = 0; i < Faces.Count; i++)
        {
            int w = windingNumber[i];
            var face = Faces[i];
            if (w < 0)
            {
                neg.Add(face);
            }
            else if (w > 0)
            {
                pos.Add(face);
            }
        }
        return (neg, pos);
    }

    /// <summary>
    /// Klassifiziert Faces basierend auf den übergebenen Kanten. 
    /// </summary>
    public ReadOnlySpan<int> ClassifyFaces()
    {
        int faceCount = Faces.Count;
        var windingById = _faceWindingCache;
        if (windingById.Length < faceCount)
        {
            Array.Resize(ref _faceWindingCache, faceCount);
            windingById = _faceWindingCache;
        }
        Array.Fill(windingById, int.MinValue);

        var nextWindingById = _faceNextWindingCache;
        if (nextWindingById.Length < faceCount)
        {
            Array.Resize(ref _faceNextWindingCache, faceCount);
            nextWindingById = _faceNextWindingCache;
        }
        Array.Fill(nextWindingById, int.MinValue);

        var finalizedFaces = new BitSet128();
        var nextLevelFaces = new BitSet128();
        var touchedNextLevel = _faceTouchedIdsCache;
        var currentLevel = _faceLevelListCache;
        var nextLevel = _faceNextLevelListCache;
        currentLevel.Clear();
        currentLevel.Add(Exterior);
        nextLevel.Clear();
        touchedNextLevel.Clear();
        var floodQueue = _faceQueueCache;

        windingById[Exterior.Id] = 0;

        while (currentLevel.Count > 0)
        {
            nextLevelFaces.Clear();
            nextLevel.Clear();

            foreach (var seedFace in currentLevel)
            {
                int seedId = seedFace.Id;
                if (!finalizedFaces.Add(seedId))
                    continue;

                floodQueue.Clear();
                floodQueue.Enqueue(seedFace);

                while (floodQueue.TryDequeue(out var fA))
                {
                    int wA = windingById[fA.Id];

                    foreach (var she in fA.Boundary)
                    {
                        var stw = she.Twin;
                        var fB = stw.Face;
                        int faceIdB = fB.Id;
                        if (finalizedFaces.Contains(faceIdB))
                            continue;

                        int delta = 0;
                        if (she.IsFixed) delta--; // Wir gehen GEGEN die Ring-Richtung
                        if (stw.IsFixed) delta++; // Wir gehen MIT der Ring-Richtung

                        if (delta == 0)
                        {
                            windingById[faceIdB] = wA;
                            finalizedFaces.Add(faceIdB);
                            floodQueue.Enqueue(fB);
                            continue;
                        }

                        int targetW = wA + delta;
                        int currentW = nextWindingById[faceIdB];
                        if (currentW == int.MinValue)
                        {
                            nextWindingById[faceIdB] = targetW;
                            touchedNextLevel.Add(faceIdB);
                            if (nextLevelFaces.Add(faceIdB))
                            {
                                nextLevel.Add(fB);
                            }
                        }
                        else if (Math.Abs(targetW) > Math.Abs(currentW))
                        {
                            nextWindingById[faceIdB] = targetW;
                        }
                    }
                }
            }

            currentLevel.Clear();
            foreach (var face in nextLevel)
            {
                if (!finalizedFaces.Contains(face.Id))
                {
                    windingById[face.Id] = nextWindingById[face.Id];
                    currentLevel.Add(face);
                }
            }
            nextLevel.Clear();

            foreach (int faceId in touchedNextLevel)
            {
                nextWindingById[faceId] = int.MinValue;
            }
            touchedNextLevel.Clear();
        }

        return windingById.AsSpan(0, faceCount);
    }

}

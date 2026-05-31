using CityGmlElements.Errors;

using CityGmlGeometry;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;


public static class SurfaceCheck
{
    internal static bool TryCreatePolygonPatch(
        string surfaceId, int pointOffset,
        in Precision precision,
        Vector128<double> min, Vector128<double> max,
        ReadOnlySpan<Vector128<double>> inputPoints,
        ReadOnlySpan<OrientedEdge> inputBoundaryEdges,
        out Vector128<double>[] outputPoints,
        out SurfaceContour? outputBoundary,
        out SurfaceError surfaceErrors)
    {
        surfaceErrors = SurfaceError.None;
        if (inputPoints.Length < 3 || inputBoundaryEdges.Length < 3)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failure;
        }

        if (!Partition.TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance, out var maxIntegerCoords))
        {
            surfaceErrors = SurfaceError.InvalidTopology;
            goto Failure;
        }

        if (!TryInner(surfaceId, 5, false, precision, scaleToInteger, scaleToDouble, deduplicationTolerance,
         maxIntegerCoords, min, max, inputPoints, inputBoundaryEdges, out var subVertices,
         out OrientedEdge[] boundaryEdges, out ReadOnlySpan<Face> polygonFaces, out var usedSubVertices,
         out int subHalfEdgesCount, out surfaceErrors))
        {
            goto Failure;
        }

        var contourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
        var contourPointIndices = new FastBitSet.Builder(subVertices.Length);
        outputPoints = new Vector128<double>[usedSubVertices.Count];
        var vertexMap = new int[subVertices.Length];
        int idx = 0;
        foreach (int svi in usedSubVertices)
        {
            var sv = subVertices[svi];
            int newIdx = pointOffset + idx;
            vertexMap[sv.Id] = newIdx;
            outputPoints[idx++] = sv.Point;
            contourPointIndices.Add(newIdx);
        }
        foreach (var edge in boundaryEdges)
        {
            contourEdges.Add(new OrientedEdge(vertexMap[edge.Source], vertexMap[edge.Target]));
        }

        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges);

        //outputPatch = SurfacePatch.Create(boundaryEdges, polygonFaces, vertexMap, subHalfEdgesCount);
        return true;
    Failure:
        outputPoints = Array.Empty<Vector128<double>>();
        outputBoundary = null;
        return false;
    }

    internal static bool TryMergePolygonEdges(
        string surfaceId,
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> inputPoints3d,
        SurfaceContour surfaceContour,
        out Vector256<double>[] newPoints,
        out SurfaceContour? outputBoundary)
    {
        if (inputPoints3d.Length < surfaceContour.PointIndices.Count
            || surfaceContour.PointIndices.Count < 3
            || surfaceContour.Edges.Count < 3)
        {
            goto Failure;
        }

        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        var points2d = new Vector128<double>[surfaceContour.PointIndices.Count];
        var point3dto2dMapping = new int[inputPoints3d.Length];
        int idx = 0;
        foreach (int pi in surfaceContour.PointIndices)
        {
            var p = surfacePlane.ProjectToLocal(inputPoints3d[pi]);
            point3dto2dMapping[pi] = idx;
            points2d[idx++] = p;
            min = Vector128.Min(min, p);
            max = Vector128.Max(max, p);
        }

        if (!Partition.TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance, out var maxIntegerCoords))
        {
            goto Failure;
        }

        var edges = new OrientedEdge[surfaceContour.Edges.Count];
        idx = 0;
        foreach (var edge in surfaceContour.Edges)
        {
            edges[idx++] = new OrientedEdge(point3dto2dMapping[edge.Source], point3dto2dMapping[edge.Target]);
        }

        if (!TryInner(surfaceId, 5, true, precision, scaleToInteger, scaleToDouble, deduplicationTolerance,
             maxIntegerCoords, min, max, points2d, edges, out var subVertices,
             out OrientedEdge[] boundaryEdges, out ReadOnlySpan<Face> polygonFaces, out var usedSubVertices,
             out int subHalfEdgesCount, out _))
        {
            goto Failure;
        }

        var contourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
        var contourPointIndices = new FastBitSet.Builder(subVertices.Length);
        var vertexMap = new int[subVertices.Length];
        int offset = inputPoints3d.Length;
        var newPointsList = new List<Vector256<double>>(usedSubVertices.Count);
        foreach (var svi in usedSubVertices)
        {
            var sv = subVertices[svi];
            int pointIndex = -1;
            var svPoint = sv.Point;
            var point3d = surfacePlane.ProjectToGlobal(svPoint);
            for (idx = 0; idx < inputPoints3d.Length; idx++)
            {
                var point = inputPoints3d[idx];
                if (point3d.EqualsApprox(point, precision.PointThresholdSquared))
                {
                    pointIndex = idx;
                    break;
                }
            }
            if (pointIndex < 0)
            {
                int newIdx = offset + newPointsList.Count;
                vertexMap[svi] = newIdx;
                contourPointIndices.Add(newIdx);
                newPointsList.Add(surfacePlane.ProjectToGlobal(svPoint));
            }
            else
            {
                vertexMap[svi] = pointIndex;
                contourPointIndices.Add(pointIndex);
            }
        }
        foreach (var edge in boundaryEdges)
        {
            contourEdges.Add(new OrientedEdge(vertexMap[edge.Source], vertexMap[edge.Target]));
        }


        newPoints = newPointsList.ToArray();
        //outputPatch = SurfacePatch.Create(boundaryEdges, polygonFaces, vertexMap, subHalfEdgesCount);
        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges);

        return true;
    Failure:
        newPoints = Array.Empty<Vector256<double>>();
        outputBoundary = null;
        return false;
    }

    internal static bool GetTriangles(
        string surfaceId,
        in Precision precision,
        IPlane surfacePlane,
        SurfaceContour surfaceContour,
        ReadOnlySpan<Vector256<double>> inputPoints3d,
        out int[] triangles)
    {
        if (inputPoints3d.Length < surfaceContour.PointIndices.Count
            || surfaceContour.PointIndices.Count < 3
            || surfaceContour.Edges.Count < 3)
        {
            goto Failure;
        }

        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        var points2d = new Vector128<double>[surfaceContour.PointIndices.Count];
        var point3dto2dMapping = new int[inputPoints3d.Length];
        var point2dto3dMapping = new int[points2d.Length];
        int idx = 0;
        foreach (int pi in surfaceContour.PointIndices)
        {
            var p = surfacePlane.ProjectToLocal(inputPoints3d[pi]);
            point3dto2dMapping[pi] = idx;
            point2dto3dMapping[idx] = pi;
            points2d[idx++] = p;
            min = Vector128.Min(min, p);
            max = Vector128.Max(max, p);
        }

        if (!Partition.TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance, out var maxIntegerCoords))
        {
            goto Failure;
        }

        // deduplicate points and average their positions, to avoid issues with coincident points
        var uniquePoints = Partition.DeduplicateAndAverage(points2d, min, scaleToInteger,
            deduplicationTolerance, out int[] mapping);

        var partition = new Partition(uniquePoints.Length, min, max, scaleToInteger, scaleToDouble, maxIntegerCoords);

        var inputSubVertices = new SubVertex[points2d.Length];
        var vertexMap = new Dictionary<int, int>(uniquePoints.Length + 4);
        //var partition = new Partition(inputPoints.Length, min, max);
        for (int i = 0; i < mapping.Length; i++)
        {
            var v = partition.InsertPoint(uniquePoints[mapping[i]]).SubVertex;
            inputSubVertices[i] = v;
            vertexMap[v.Id] = point2dto3dMapping[mapping[i]];
        }

        foreach (var edge in surfaceContour.Edges)
        {
            if (!partition.TryConstraintSegment(
                inputSubVertices[point3dto2dMapping[edge.Source]].Vertex!,
                inputSubVertices[point3dto2dMapping[edge.Target]].Vertex!))
            {
#if false
                partition.WriteSvg("debug_constraint.svg", []);
#endif
                goto Failure;
            }
        }

        if (partition.GetPolygonFaces(out var polygonFacesList) != SurfaceError.None || polygonFacesList.Count == 0)
        {
            goto Failure;
        }

        triangles = new int[polygonFacesList.Count * 3];

        for(int i = 0; i < polygonFacesList.Count; i++)
        {
            int j = i * 3;
            var she = polygonFacesList[i].Anchor;
            triangles[j + 0] = vertexMap[she.Origin.Id];
            triangles[j + 1] = vertexMap[she.Next.Origin.Id];
            triangles[j + 2] = vertexMap[she.Prev.Origin.Id];
        }


        return true;
    Failure:
        triangles = [];
        return false;
    }


    private static bool TryInner(
        string surfaceId,
         int count, bool dounion,
         in Precision precision,
         Vector128<double> scaleToInteger,
         Vector128<double> scaleToDouble,
         double deduplicationTolerance,
         Vector128<long> maxIntegerCoords,
         Vector128<double> min,
         Vector128<double> max,
         ReadOnlySpan<Vector128<double>> inputPoints,
         ReadOnlySpan<OrientedEdge> inputBoundaryEdges,
         out SubVertex[] subVertices,
         out OrientedEdge[] boundaryEdges,
         out ReadOnlySpan<Face> polygonFaces,
         out FastBitSet.Builder usedSubVertices,
         out int subHalfEdgesCount,
         out SurfaceError surfaceErrors)
    {
        if (count == 0)
        {
            surfaceErrors = SurfaceError.InvalidTopology;
            goto Failure;
        }
        if (inputPoints.Length < 3 || inputBoundaryEdges.Length < 3)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failure;
        }
        surfaceErrors = SurfaceError.None;

        // deduplicate points and average their positions, to avoid issues with coincident points
        var uniquePoints = Partition.DeduplicateAndAverage(inputPoints, min, scaleToInteger,
            deduplicationTolerance, out int[] mapping);

        var partition = new Partition(uniquePoints.Length, min, max, scaleToInteger, scaleToDouble, maxIntegerCoords);

        var inputSubVertices = new SubVertex[inputPoints.Length];
        //var partition = new Partition(inputPoints.Length, min, max);
        for (int i = 0; i < mapping.Length; i++)
        {
            inputSubVertices[i] = partition.InsertPoint(uniquePoints[mapping[i]]).SubVertex;
        }

        var constraintEdges = new List<OrientedEdge>();
        foreach (var edge in inputBoundaryEdges)
        {
            if (!partition.TryConstraintSegment(
                inputSubVertices[edge.Source].Vertex!,
                inputSubVertices[edge.Target].Vertex!))
            {
                constraintEdges.Add(edge);
            }
        }

        foreach (var edge in constraintEdges)
        {
            if (!partition.InsertConstraintSegment(
                inputSubVertices[edge.Source].Vertex!,
                inputSubVertices[edge.Target].Vertex!))
            {
                surfaceErrors = SurfaceError.InvalidTopology;
                goto Failure;
            }
        }

        surfaceErrors = partition.GetPolygonFaces(out var polygonFacesList, dounion);
        if (surfaceErrors != SurfaceError.None)
        {
            goto Failure;
        }
        if (polygonFacesList.Count == 0)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failure;
        }
        polygonFaces = CollectionsMarshal.AsSpan(polygonFacesList);
        usedSubVertices = new FastBitSet.Builder(partition.SubVertices.Count);
        var boundarySubHalfEdges = new FastBitSet.Builder(partition.SubHalfEdges.Count);
        partition.GetFaceComponentBoundary(polygonFaces, boundarySubHalfEdges);
        if (!partition.GetComponentRings(precision, boundarySubHalfEdges, usedSubVertices, out boundaryEdges, out bool removedCollinear, out bool hasNewVertices)
            || usedSubVertices.Count < 3 || boundaryEdges.Length < 3)
        {
            surfaceErrors = SurfaceError.InvalidTopology;
#if false
            partition.WriteSvg("invalidTopology", []);
#endif
            goto Failure;
        }

        if (!partition.IsTriangulation || removedCollinear || hasNewVertices)
        {
            var newMapping = new int[partition.SubVertices.Count];
            var newInputPoints = new Vector128<double>[usedSubVertices.Count];
            int idx = 0;
            foreach (int svi in usedSubVertices)
            {
                newMapping[svi] = idx;
                newInputPoints[idx++] = partition.SubVertices[svi].Point;
            }
            for (int i = 0; i < boundaryEdges.Length; i++)
            {
                var edge = boundaryEdges[i];
                boundaryEdges[i] = new OrientedEdge(newMapping[edge.Source], newMapping[edge.Target]);
            }
            return TryInner(surfaceId, --count, false, precision, scaleToInteger, scaleToDouble, deduplicationTolerance, maxIntegerCoords,
                min, max, newInputPoints, boundaryEdges, out subVertices, out boundaryEdges, out polygonFaces,
                out usedSubVertices, out subHalfEdgesCount, out surfaceErrors);
        }
#if false
        var wn = partition.ClassifyFaces();
        partition.WriteSvg($"{surfaceId}_final", wn);
#endif
        subVertices = partition.SubVertices.ToArray();
        subHalfEdgesCount = partition.SubHalfEdges.Count;
        return true;
    Failure:
        subVertices = Array.Empty<SubVertex>();
        usedSubVertices = new FastBitSet.Builder(0);
        boundaryEdges = [];
        polygonFaces = [];
        subHalfEdgesCount = 0;
        return false;
    }



} // class

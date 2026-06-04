using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.InteropServices;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{

    /// <summary>
    /// Merges two compatible surfaces and updates the shared contour state.
    /// </summary>
    private bool TryMergeSurfacePair(
        int sourceSurfaceIndex,
        int targetSurfaceIndex,
        SurfaceContour source,
        SurfaceContour target,
        IPlane mergedPlane)
    {
        var points3d = CollectionsMarshal.AsSpan(Points);
        var merged = source.Merge(Precision, points3d, target);

        if (!SurfaceCheck.TryMergePolygonEdges(
                $"{SurfaceGmlIds[targetSurfaceIndex]}_{SurfaceGmlIds[sourceSurfaceIndex]}",
                Precision,
                mergedPlane,
                points3d,
                merged,
                out var newPoints,
                out var output) || output is null)
        {
            return false;
        }
        if (newPoints.Length > 0)
        {
            Points.AddRange(newPoints);
        }

        SurfaceContours[targetSurfaceIndex] = output;
        SurfaceContours[sourceSurfaceIndex] = SurfaceContour.Empty;
        SurfaceErrors[sourceSurfaceIndex] |= SurfaceError.RemovedDueMerging | SurfaceError.Removed;
        SurfacePlanes[targetSurfaceIndex] = mergedPlane;

        return true;
    }


    /// <summary>
    /// Recalculates the current point positions after topology changes.
    /// </summary>
    private bool RecalculatePoints()
    {
        for(int vertex = 0; vertex < Points.Count; vertex++)
        {
            var incidentSurfaces = PointSurfaces[vertex];
            if(incidentSurfaces.Count == 0)
                continue;
            if (incidentSurfaces.Count == 1)
                return false;
            if (!TryRecalculateVertex(vertex, incidentSurfaces))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Selects the best surface combination for a vertex with many incident surfaces.
    /// </summary>
    private bool TryRecalculateVertex(int vertex, BitSet incidentSurfaces)
    {
        Span<int> selectedSurfaceIndices = stackalloc int[3];
        if (incidentSurfaces.Count == 2)
        {
            int write = 0;
            foreach (int surfaceIndex in incidentSurfaces)
            {
                selectedSurfaceIndices[write++] = surfaceIndex;
            }

            return TryProjectVertex(vertex, selectedSurfaceIndices[..2]);
        }
        if (incidentSurfaces.Count == 3)
        {
            int write = 0;
            foreach (int surfaceIndex in incidentSurfaces)
            {
                selectedSurfaceIndices[write++] = surfaceIndex;
            }
            return TryProjectVertex(vertex, selectedSurfaceIndices[..3]);
        }


        var candidates = new List<PointPlaneCandidate>(incidentSurfaces.Count);
        var keep = new BitSet();
        foreach (int surfaceIndex in incidentSurfaces)
        {
            candidates.Add(new PointPlaneCandidate(
                surfaceIndex, 
                SurfacePlanes[surfaceIndex], 
                SurfaceContours[surfaceIndex].Area));
            if (!(SurfaceContours[surfaceIndex].IsTriangle || SurfaceTypes[surfaceIndex] == SurfaceType.Roof))
            {
                keep.Add(surfaceIndex);
            }
        }
        if (keep.Count > 3)
        {
            return false;
        }
        if (keep.Count == 3)
        {
            int write = 0;
            foreach (int surfaceIndex in keep)
            {
                selectedSurfaceIndices[write++] = surfaceIndex;
            }
            return TryProjectVertex(vertex, selectedSurfaceIndices[..3]);
        }
        var results = new List<(double q, int s1, int s2, int s3)>(candidates.Count);
        for (int i = 0; i < candidates.Count - 2; i++)
        {
            var ci = candidates[i];
            for (int j = i + 1; j < candidates.Count - 1; j++)
            {
                var cj = candidates[j];
                for (int k = j + 1; k < candidates.Count; k++)
                {
                    var ck = candidates[k];
                    selectedSurfaceIndices[0] = ci.SurfaceIndex;
                    selectedSurfaceIndices[1] = cj.SurfaceIndex;
                    selectedSurfaceIndices[2] = ck.SurfaceIndex;
                    if (TryProjectVertex(vertex, selectedSurfaceIndices))
                    {
                        results.Add((IPlane.ComputeIntersectionQuality(
                            ci.SurfacePlane, cj.SurfacePlane, ck.SurfacePlane,
                            ci.Area, cj.Area, ck.Area),
                            ci.SurfaceIndex, cj.SurfaceIndex, ck.SurfaceIndex));
                    }
                }
            }
        }
        // take best result with at least as many kept surfaces as possible
        results.Sort((a, b) => b.q.CompareTo(a.q));
        foreach (var (q, s1, s2, s3) in results)
        {
            int used = keep.Contains(s1) ? 1 : 0;
            used += keep.Contains(s2) ? 1 : 0;
            used += keep.Contains(s3) ? 1 : 0;
            if (used >= keep.Count)
            {
                keep.Add(s1);
                keep.Add(s2);
                keep.Add(s3);
                foreach (var c in candidates)
                {
                    if (!keep.Contains(c.SurfaceIndex))
                    {
                        TriangleMeshSurfaces.Add(c.SurfaceIndex);
                    }
                }
                return true;
            }
        }

        return false;
    }

    private bool TryProjectVertex(int vertex, ReadOnlySpan<int> surfaceIndices)
    {
        switch (surfaceIndices.Length)
        {
            case 2:
                {
                    var planeA = SurfacePlanes[surfaceIndices[0]];
                    var planeB = SurfacePlanes[surfaceIndices[1]];
                    var currentPoint = Points[vertex];
                    if (!IPlane.ProjectToIntersectionLine(planeA, planeB, currentPoint,
                        out var adjusted, out double differenceSquared)
                        || differenceSquared > 2 * Precision.PointThresholdSquared)
                    {
                        return false;
                    }

                    if (differenceSquared > Precision.DecimalsThresholdSquared)
                    {
                        Points[vertex] = adjusted;
                    }

                    return true;
                }
            case 3:
                {
                    var planeA = SurfacePlanes[surfaceIndices[0]];
                    var planeB = SurfacePlanes[surfaceIndices[1]];
                    var planeC = SurfacePlanes[surfaceIndices[2]];

                    var currentPoint = Points[vertex];
                    if (!IPlane.IntersectThreePlanes(planeA, planeB, planeC, currentPoint,
                        out var adjusted, out double differenceSquared)
                        || differenceSquared > 3 * Precision.PointThresholdSquared)
                    {
                        return false;
                    }

                    if (differenceSquared > Precision.DecimalsThresholdSquared)
                    {
                        Points[vertex] = adjusted;
                    }

                    return true;
                }
            default:
                return false;
        }
    }
}

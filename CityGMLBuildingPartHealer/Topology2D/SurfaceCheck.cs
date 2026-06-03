using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;


/// <summary>
/// Performs 2D topology cleanup, ring reconstruction, and triangulation support.
/// </summary>
public static class SurfaceCheck
{
    /// <summary>
    /// Builds a cleaned polygon patch from the input boundary edges.
    /// </summary>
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

        if (!TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance, out var maxIntegerCoords))
        {
            surfaceErrors = SurfaceError.InvalidTopology;
            goto Failure;
        }

        if (!TryInner(surfaceId, 5, false, precision, scaleToInteger, scaleToDouble, deduplicationTolerance,
         maxIntegerCoords, min, max, inputPoints, inputBoundaryEdges, out var subVertices,
         out OrientedEdge[] boundaryEdges, out var usedSubVertices, out surfaceErrors))
        {
            goto Failure;
        }

        var contourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
        var contourPointIndices = new BitSet();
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

        return true;
    Failure:
        outputPoints = [];
        outputBoundary = null;
        return false;
    }

    /// <summary>
    /// Tries to merge a surface contour back into a shared polygon boundary.
    /// </summary>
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

        if (!TryDetermineGridScale(min, max, precision.PointThreshold,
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
             out OrientedEdge[] boundaryEdges, out var usedSubVertices,
             out _))
        {
            goto Failure;
        }

        var contourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
        var contourPointIndices = new BitSet();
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


        newPoints = [.. newPointsList];
        //outputPatch = SurfacePatch.Create(boundaryEdges, polygonFaces, vertexMap, subHalfEdgesCount);
        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges);

        return true;
    Failure:
        newPoints = [];
        outputBoundary = null;
        return false;
    }

    /// <summary>
    /// Triangulates a surface contour inside the local 2D plane.
    /// </summary>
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

        if (!TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance, out var maxIntegerCoords))
        {
            goto Failure;
        }

        // deduplicate points and average their positions, to avoid issues with coincident points
        var uniquePoints = DeduplicateAndAverage(points2d, min, scaleToInteger,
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
         out BitSet usedSubVertices,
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
        var uniquePoints = DeduplicateAndAverage(inputPoints, min, scaleToInteger,
            deduplicationTolerance, out int[] mapping);

        var partition = new Partition(uniquePoints.Length, min, max, scaleToInteger, scaleToDouble, maxIntegerCoords);

        var inputSubVertices = new SubVertex[inputPoints.Length];
        //var partition = new Partition(inputPoints.Length, min, max);
        for (int i = 0; i < mapping.Length; i++)
        {
            inputSubVertices[i] = partition.InsertPoint(uniquePoints[mapping[i]]).SubVertex;
#if false
            partition.WriteSvg($"initial_inner.svg", []);
#endif
        }

#if false
        partition.WriteSvg($"initial.svg", []);
#endif

        var constraintEdges = new List<OrientedEdge>();
        foreach (var edge in inputBoundaryEdges)
        {
            if (!partition.TryConstraintSegment(
                inputSubVertices[edge.Source].Vertex!,
                inputSubVertices[edge.Target].Vertex!))
            {
                constraintEdges.Add(edge);
            }
#if false
            partition.WriteSvg($"segment.svg", []);
#endif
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
        var polygonFaces = CollectionsMarshal.AsSpan(polygonFacesList);
        partition.GetFaceComponentBoundary(polygonFaces, out var boundarySubHalfEdges);
        if (!partition.GetComponentRings(precision, boundarySubHalfEdges, out usedSubVertices, out boundaryEdges, out bool removedCollinear, out bool hasNewVertices)
            || usedSubVertices.Count < 3 || boundaryEdges.Length < 3)
        {
            surfaceErrors = SurfaceError.InvalidTopology;
#if DEBUG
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
                min, max, newInputPoints, boundaryEdges, out subVertices, out boundaryEdges,
                out usedSubVertices, out surfaceErrors);
        }
#if DEBUG
        var wn = partition.ClassifyFaces();
        partition.WriteSvg($"{surfaceId}_final", wn);
#endif
        subVertices = [.. partition.SubVertices];
        return true;
    Failure:
        subVertices = [];
        usedSubVertices = new BitSet();
        boundaryEdges = [];
        return false;
    }

    #region Helper
    public static readonly Vector128<double> MaxGridLimit = Vector128.Create((double)(Partition.MaxCoordinate));

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool TryDetermineGridScale(
        Vector128<double> min,
        Vector128<double> max,
        double tolerance,
        out Vector128<double> scaleToInteger,
        out Vector128<double> scaleToDouble,
        out double deduplicationTolerance,
        out Vector128<long> maxIntegerCoords)
    {
        // 1. Die echte Ausdehnung (Breite und Höhe) im Raum parallel berechnen
        Vector128<double> size = max - min;
        double sizeX = size.GetElement(0);
        double sizeY = size.GetElement(1);

        // 2. Wunsch-Skalierung berechnen (10-mal feiner als die Toleranz)
        // Beispiel: Toleranz 0.001 m -> Wunsch-Zellengröße 0.0001 m -> Faktor 10000.0
        double targetScale = 1.0 / (tolerance / 10.0);

        // 3. Prüfen, ob die größte Ausdehnung mit dieser Skalierung das Int32-Limit sprengt
        double maxExtent = Math.Max(sizeX, sizeY);

        if (maxExtent * targetScale > (int.MaxValue - 1))
        {
            // Die Geometrie ist zu groß für den Wunsch-Faktor! 
            // Wir versuchen dynamisch den maximal erlaubten Faktor für dieses Polygon zu berechnen:
            targetScale = (int.MaxValue - 1) / maxExtent;

            // Sicherheitsprüfung: Ist dieser Notfall-Faktor immer noch feiner oder gleich der Toleranz?
            // Wenn das Raster gröber als die Toleranz werden müsste, versagt das System.
            if (targetScale < (1.0 / tolerance))
            {
                scaleToInteger = Vector128<double>.Zero;
                scaleToDouble = Vector128<double>.Zero;
                deduplicationTolerance = 0.0;
                maxIntegerCoords = Vector128<long>.Zero;
                return false; // Polygon ist schlicht zu riesig für diesen Zahlenraum
            }
        }

        // 4. Die finalen Ausgabeparameter im Register und als Skalar aufbauen
        scaleToInteger = Vector128.Create(targetScale);
        scaleToDouble = Vector128.Create(1.0 / targetScale);

        // Die Toleranz umgerechnet in Gittereinheiten für deine "DeduplicateAndAverage"-Methode
        deduplicationTolerance = tolerance * targetScale;

        // 5. Maximale Ganzzahlen-Koordinaten berechnen, die real auftreten werden
        // Wir skalieren die tatsächliche maximale Ausdehnung und runden sie mathematisch korrekt
        Vector128<double> scaledMax = size * scaleToInteger;
        Vector128<double> roundedMax = Vector128.Ceiling(scaledMax);
        maxIntegerCoords = Vector128.ConvertToInt64(roundedMax);

        return true;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<long>[] DeduplicateAndAverage(
        ReadOnlySpan<Vector128<double>> inputPoints,
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        double deduplicationTolerance,
        out int[] mapping)
    {
        int vertexCount = inputPoints.Length;
        mapping = new int[vertexCount];
        if (vertexCount == 0) return [];

        // 1. Alle Punkte mithilfe der vorbereiteten Werte in das feine Integer-Gitter konvertieren
        // Nutzt deine optimierte ToIntegerGrid-Logik parallel im Register
        var gridPoints = new Vector128<long>[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            gridPoints[i] = inputPoints[i].ToIntegerGrid(min, scaleToInteger);
        }

        // Toleranz quadratisch im Integer-Raum (Gittereinheiten) berechnen
        long toleranceUnits = (long)deduplicationTolerance;
        long toleranceUnitsSq = toleranceUnits * toleranceUnits;

        // 2. Union-Find (Disjoint Set) Strukturen mieten (GC-Schonung)
        int[] parents = ArrayPool<int>.Shared.Rent(vertexCount);
        int[] sizes = ArrayPool<int>.Shared.Rent(vertexCount);
        for (int i = 0; i < vertexCount; i++)
        {
            parents[i] = i;
            sizes[i] = 1;
        }

        // 3. Cluster im Integer-Raum bestimmen (O(N²) - bei max. 280 Punkten unter 1µs!)
        // Da wir mit den originalen Grid-Koordinaten vergleichen, bleibt die Metrik absolut starr
        for (int i = 0; i < vertexCount; i++)
        {
            var pI = gridPoints[i];
            for (int j = 0; j < i; j++)
            {
                var diff = pI - gridPoints[j];
                long distSq = Vector128.Dot(diff, diff);

                if (distSq <= toleranceUnitsSq)
                {
                    Union(parents, sizes, i, j);
                }
            }
        }

        // 4. Eindeutige Indizes vergeben und Schwerpunkte aufbauen
        int[] rootToNext = ArrayPool<int>.Shared.Rent(vertexCount);
        Array.Fill(rootToNext, -1);

        var sums = ArrayPool<Vector128<long>>.Shared.Rent(vertexCount);
        Array.Fill(sums, Vector128<long>.Zero);
        int[] counts = ArrayPool<int>.Shared.Rent(vertexCount);
        Array.Fill(counts, 0);

        int uniqueCount = 0;

        for (int i = 0; i < vertexCount; i++)
        {
            int root = FindRoot(parents, i);
            if (rootToNext[root] < 0)
            {
                rootToNext[root] = uniqueCount++;
            }

            int finalIdx = rootToNext[root];
            mapping[i] = finalIdx; // Mapping für dein Dreiecksnetz

            sums[finalIdx] += gridPoints[i];
            counts[finalIdx]++;
        }

        // 5. Die gemittelten finalen Integer-Punkte berechnen
        var finalVertices = new Vector128<long>[uniqueCount];
        for (int i = 0; i < uniqueCount; i++)
        {
            // Ganzzahl-Mittelung (Schwerpunktbildung im Grid)
            var avg = sums[i] / counts[i];
            finalVertices[i] = avg;
        }

        // Ressourcen wieder sauber an den Pool zurückgeben
        ArrayPool<int>.Shared.Return(parents);
        ArrayPool<int>.Shared.Return(sizes);
        ArrayPool<int>.Shared.Return(rootToNext);
        ArrayPool<Vector128<long>>.Shared.Return(sums);
        ArrayPool<int>.Shared.Return(counts);

        return finalVertices;
    }

    private static int FindRoot(int[] parents, int i)
    {
        while (i != parents[i])
        {
            parents[i] = parents[parents[i]]; // Path compression
            i = parents[i];
        }
        return i;
    }

    private static void Union(int[] parents, int[] sizes, int i, int j)
    {
        int rootI = FindRoot(parents, i);
        int rootJ = FindRoot(parents, j);
        if (rootI != rootJ)
        {
            if (sizes[rootI] < sizes[rootJ])
            {
                parents[rootI] = rootJ;
                sizes[rootJ] += sizes[rootI];
            }
            else
            {
                parents[rootJ] = rootI;
                sizes[rootI] += sizes[rootJ];
            }
        }
    }

    #endregion

} // class

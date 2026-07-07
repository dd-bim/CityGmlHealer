using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{
    #region Private helpers

    private readonly record struct PointPlaneCandidate(int SurfaceIndex, IPlane SurfacePlane, double Area);

    #endregion

    #region Fields and properties

    internal readonly Precision Precision;

    internal readonly int CityGmlFileSqlId;
    internal readonly int BuildingSqlId;

    internal readonly string BuildingGmlId;
    internal readonly string? GmlId;
    internal readonly List<Surface> InvalidSurfaces;

    internal BuildingPartError Errors;

    internal readonly Vector256<double> Anchor;

    internal readonly List<Vector256<double>> Points;
    internal readonly List<SurfaceType> SurfaceTypes;
    internal readonly List<string> SurfaceGmlIds;
    internal readonly List<Dictionary<string, string>> SurfaceAttributes;
    internal readonly List<SurfaceError> SurfaceErrors;
    internal readonly List<SurfaceCorrection> SurfaceCorrections;
    internal readonly List<IPlane> SurfacePlanes;
    internal readonly List<SurfaceContour> SurfaceContours;
    internal readonly List<int[]> SurfaceTriangleIndices;
    internal readonly BitSet TriangleMeshSurfaces;

    internal List<BitSet> PointSurfaces;

    public int SurfaceCount => SurfaceGmlIds.Count;
    public int VertexCount => Points.Count;

    public bool IsValid => Errors == BuildingPartError.None;

    #endregion

    #region Construction

    private BuildingPartSolid(in Precision precision, int cityGmlFileSqlId, int buildingSqlId, BuildingPart buildingPart)
    {
        Precision = precision;
        CityGmlFileSqlId = cityGmlFileSqlId;
        BuildingSqlId = buildingSqlId;
        BuildingGmlId = buildingPart.BuildingGmlId;
        GmlId = buildingPart.PartGmlId;
        Errors = BuildingPartError.None;

        int surfaceCapacity = buildingPart.Surfaces.Length;
        int pointCapacity = buildingPart.PointCount;

        Anchor = buildingPart.Min + ((buildingPart.Max - buildingPart.Min) * Vector256.Create(0.5, 0.5, 0.5, 0.0));

        Points = new List<Vector256<double>>(pointCapacity);
        InvalidSurfaces = new List<Surface>(surfaceCapacity);

        SurfaceTypes = new List<SurfaceType>(surfaceCapacity);
        SurfaceGmlIds = new List<string>(surfaceCapacity);
        SurfaceAttributes = new List<Dictionary<string, string>>(surfaceCapacity);
        SurfaceErrors = new List<SurfaceError>(surfaceCapacity);
        SurfaceCorrections = new List<SurfaceCorrection>(surfaceCapacity);
        SurfacePlanes = new List<IPlane>(surfaceCapacity);

        SurfaceContours = new List<SurfaceContour>(surfaceCapacity);
        SurfaceTriangleIndices = new List<int[]>(surfaceCapacity);
        TriangleMeshSurfaces = new BitSet();

        PointSurfaces = [];
    }

    #endregion

    #region Healing pipeline

    /// <summary>
    /// Attempts to heal a valid building part.
    /// </summary>
    /// <returns><c>true</c> when healing succeeded; <paramref name="healedBuildingPart"/> then contains a
    /// new <see cref="BuildingPart"/> with the healed surfaces, otherwise the original part.</returns>
    public static bool TryHeal(in Precision precision, int cityGmlFileSqlId, int buildingSqlId, BuildingPart buildingPart, out BuildingPart healedBuildingPart)
    {
        healedBuildingPart = buildingPart;
        try
        {
            if (buildingPart.BuildingPartErrors != BuildingPartError.None)
            {
                return false;
            }
            var buildingPartSolid = new BuildingPartSolid(precision, cityGmlFileSqlId, buildingSqlId, buildingPart);
            int validGroundSurfaces = 0, validRoofSurfaces = 0, validWallSurfaces = 0;

            foreach (var surface in buildingPart.Surfaces)
            {
#if false
            int count = buildingPartSolid.Points.Count;
            Console.Write("Processing surface {0} of type {1} with {2} polygons and {3} points. ", surface.GmlId, surface.SurfaceType, surface.Polygons.Length, surface.PointCount);
#endif
                if (SurfaceBuilder.TryAddSurface(buildingPartSolid, surface))
                {
                    switch (surface.SurfaceType)
                    {
                        case SurfaceType.Ground:
                            validGroundSurfaces++;
                            break;
                        case SurfaceType.Roof:
                            validRoofSurfaces++;
                            break;
                        case SurfaceType.Wall:
                            validWallSurfaces++;
                            break;
                    }
#if false
                Console.WriteLine("Added {0} points.", buildingPartSolid.Points.Count - count);
#endif
                }
#if false
            else
            {
                Console.WriteLine("failed to add.");
            }
#endif

            }

            if (validGroundSurfaces + validWallSurfaces + validRoofSurfaces == 0)
            {
                buildingPartSolid.Errors |= BuildingPartError.NoValidSurfaces;
            }
            else
            {
                if (validGroundSurfaces < 1)
                    buildingPartSolid.Errors |= BuildingPartError.MissingGroundSurface;
                if (validRoofSurfaces < 1)
                    buildingPartSolid.Errors |= BuildingPartError.MissingRoofSurface;
                if (validWallSurfaces < 3)
                    buildingPartSolid.Errors |= BuildingPartError.TooFewWallSurfaces;
            }
            if (buildingPartSolid.Errors != BuildingPartError.None)
            {
                goto Failed;
            }

            buildingPartSolid.DeduplicateVertices();

            if (!buildingPartSolid.MergeSurfaces())
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
                goto Failed;
            }

#if false
        buildingPartSolid.DumpFailedDebugState(precision, suffix: "before_orient");
#endif

            if (!buildingPartSolid.FindHolesAndOrientSurfaces())
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
#if false
            buildingPartSolid.DumpFailedDebugState(precision, suffix: "failed");
#endif
                goto Failed;
            }
#if false
        buildingPartSolid.DumpFailedDebugState(precision, suffix: "before_recalc");
#endif

            if (!buildingPartSolid.RecalculatePoints())
            {
                buildingPartSolid.Errors |= BuildingPartError.HealingFailed;
#if false
            buildingPartSolid.DumpFailedDebugState(precision, suffix: "failed");
#endif
                goto Failed;
            }
#if false
        buildingPartSolid.DumpFailedDebugState(precision, suffix: "before_healing");
#endif

            if (!buildingPartSolid.TryCreateHealedBuildingPart(buildingPart, out healedBuildingPart))
            {
#if false
            buildingPartSolid.DumpFailedDebugState(precision, suffix: "failed");
#endif
                goto Failed;
            }
#if false
        buildingPartSolid.WriteObj(suffix: "healed");
#endif
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Exception during healing: {ex}");
            goto Failed;
        }
        Failed:
        healedBuildingPart = buildingPart;
        return false;
    }

    #endregion

    #region Debug helpers

#if false
    /// <summary>
    /// Rebuilds debug triangle data for valid surfaces and exports the current state as OBJ.
    /// </summary>
    private void DumpFailedDebugState(in Precision precision, string suffix)
    {
        var points3d = CollectionsMarshal.AsSpan(Points);
        for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
        {
            if (SurfaceErrors[surfaceIndex] != SurfaceError.None || SurfaceTriangleIndices[surfaceIndex].Length > 0)
            {
                continue;
            }

            if (SurfaceCheck.GetTriangles(
                    SurfaceGmlIds[surfaceIndex],
                    precision,
                    SurfacePlanes[surfaceIndex],
                    SurfaceContours[surfaceIndex],
                    points3d,
                    out int[] triangles))
            {
                SurfaceTriangleIndices[surfaceIndex] = triangles;
            }
        }

        WriteObj(null, suffix);
    }
#endif

    #endregion

    #region Deduplication

    internal void DeduplicateVertices()
    {
        int vertexCount = Points.Count;
        if (vertexCount < 2)
        {
            return;
        }

        // Globales Vertex-Welding über das Voxel-Grid in Deduplication
        var span = CollectionsMarshal.AsSpan(Points);
        if (!Deduplication.Deduplicate3d(span, Precision.Decimals, Precision.PointThreshold,
                out _, out _, out var uniquePoints, out var mapping))
        {
            // Gebiet/Parameter für das Welding ungeeignet — Punkte unverändert lassen
            return;
        }

        // Mapping immer anwenden: auch ohne Verschmelzung sind die Ausgabepunkte
        // aufs Gitter gerundet und ihre Reihenfolge ist nicht garantiert die der Eingabe
        foreach (var surfaceContour in SurfaceContours)
        {
            surfaceContour.UpdateIndices(mapping);
        }

        Points.Clear();
        Points.AddRange(uniquePoints);
    }

    #endregion

    #region Find Holes

    private bool FindHolesAndOrientSurfaces()
    {
        var grounds = new BitSet();
        var walls = new BitSet();
        var roofs = new BitSet();
        for (int i = 0; i < SurfaceTypes.Count; i++)
        {
            if (SurfaceErrors[i] != SurfaceError.None)
                continue;

            if (SurfaceContours[i].IsInValid)
            {
                SurfaceErrors[i] = SurfaceError.InvalidTopology;
                continue;
            }

            switch (SurfaceTypes[i])
            {
                case SurfaceType.Ground:
                    grounds.Add(i);
                    break;
                case SurfaceType.Wall:
                    walls.Add(i);
                    break;
                case SurfaceType.Roof:
                    roofs.Add(i);
                    break;
            }
        }

        if(grounds.Count == 0 || walls.Count < 3 || roofs.Count == 0)
        {
            return false;
        }

        var pointSpan = CollectionsMarshal.AsSpan(Points);
        // Split edges
        foreach (var ground in grounds)
        {
            var groundContour = SurfaceContours[ground];
            foreach (var wall in walls)
            {
                var wallContour = SurfaceContours[wall];
                groundContour.AddCollinearPoints(Precision, pointSpan, wallContour.PointIndices);
                wallContour.AddCollinearPoints(Precision, pointSpan, groundContour.PointIndices);
            }
        }
        foreach (var wall in walls)
        {
            var wallContour = SurfaceContours[wall];
            foreach (var wall2 in walls)
            {
                if(wall == wall2) continue;
                var wallContour2 = SurfaceContours[wall2];
                wallContour.AddCollinearPoints(Precision, pointSpan, wallContour2.PointIndices);
                wallContour2.AddCollinearPoints(Precision, pointSpan, wallContour.PointIndices);
            }
            foreach (var roof in roofs)
            {
                var roofContour = SurfaceContours[roof];
                wallContour.AddCollinearPoints(Precision, pointSpan, roofContour.PointIndices);
                roofContour.AddCollinearPoints(Precision, pointSpan, wallContour.PointIndices);
            }
        }
        foreach (var roof in roofs)
        {
            var roofContour = SurfaceContours[roof];
            foreach (var roof2 in roofs)
            {
                var roofContour2 = SurfaceContours[roof2];
                roofContour.AddCollinearPoints(Precision, pointSpan, roofContour2.PointIndices);
                roofContour2.AddCollinearPoints(Precision, pointSpan, roofContour.PointIndices);
            }
        }

        if (!grounds.TryGetFirst(out int currentSurface))
        {
            return false;
        }

        // initialize with the first surface contour, which must be a ground surface, and build up from there by connecting neighboring surfaces through shared edges
        var edges = new Dictionary<OrientedEdge, int>();
        foreach (var edge in SurfaceContours[currentSurface].Edges)
        {
            edges[edge] = currentSurface;
        }
        if (edges.Count < 3)
        {
            return false;
        }
        grounds.Remove(currentSurface);
        var usedVertices = new BitSet[VertexCount];
        for (int i = 0; i < usedVertices.Length; i++)
        {
            usedVertices[i] = new BitSet();
        }

        // First check all Walls, then the remaining grounds, and finally the roofs
        // Because: grounds are only connected to walls,
        // and walls are connected to both grounds and roofs,
        // but roofs are not connected to grounds directly. 
        BitSet[] surfaceSets = [walls, grounds, roofs];
        for (int i = 0; i < surfaceSets.Length; i++)
        {
            var surfaceSet = surfaceSets[i];
            while (surfaceSet.Any)
            {
                currentSurface = -1;
                foreach (var surfaceIndex in surfaceSet)
                {

                    var contour = SurfaceContours[surfaceIndex];
                    foreach (var edge in contour.Edges)
                    {
                        if (edges.ContainsKey(edge.Flipped))
                        {
                            currentSurface = surfaceIndex;
                            break;
                        }
                        if (edges.ContainsKey(edge))
                        {
                            SurfaceContours[surfaceIndex] = contour.InvertedOrientation();
                            SurfacePlanes[surfaceIndex] = SurfacePlanes[surfaceIndex].Flipped();
                            currentSurface = surfaceIndex;
                            break;
                        }
                    }
                    if (currentSurface >= 0) break;
                }
                if (currentSurface < 0)
                {
                    if (i == 0)
                    {
                        surfaceSets[2].UnionWith(surfaceSet);
                        surfaceSet.Clear();
                        break;
                    }
                    return false;
                }
                foreach (var edge in SurfaceContours[currentSurface].Edges)
                {
                    var flipped = edge.Flipped;
                    if (edges.TryGetValue(flipped, out int otherSurface))
                    {
                        edges.Remove(flipped);
                        usedVertices[edge.Source].Add(otherSurface);
                        usedVertices[edge.Source].Add(currentSurface);
                        continue;
                    }
                    edges[edge] = currentSurface;
                }
                surfaceSet.Remove(currentSurface);
            }
        }

        PointSurfaces.AddRange(usedVertices);

        if(edges.Count == 0)
        {
            // All edges are connected, so the mesh is closed
            return true;
        }

        // Schließe Ringe
        if(!RingFinder.TryExtractSafeRings(edges, out var rings))
        {
            return false;
        }

        // Versuche Ringe den Surfaces zuzuordnen
        for (int i = 0; i < rings.Count; i++)
        {
            List<(int Vertex, int SurfaceIndex)>? ring = rings[i];
            var surfacesInRing = new BitSet(ring.Count);
            foreach (var (_, surfaceIndex) in ring)
            {
                surfacesInRing.Add(surfaceIndex);
            }

            // Process each extracted ring
            int minSurfaceIndex = -1;
            double minSumSq = double.MaxValue;

            foreach (int surfaceIndex in surfacesInRing)
            {
                double sum = 0;
                var plane = SurfacePlanes[surfaceIndex];
                foreach (var (pi, _) in ring)
                {
                    var dist = plane.DistanceToPoint(pointSpan[pi]);
                    double distSq = dist * dist;
                    if (distSq > Precision.PlaneThresholdSquared)
                    {
                        sum = double.MaxValue;
                        break;
                    }
                    sum += distSq;
                }
                if (sum < minSumSq)
                {
                    minSumSq = sum;
                    minSurfaceIndex = surfaceIndex;
                }
            }
            if (minSurfaceIndex < 0)
                continue;

            int src = ring[^1].Vertex;
            var contourEdges = SurfaceContours[minSurfaceIndex].Edges;
            var contourPoints = SurfaceContours[minSurfaceIndex].PointIndices;
            var newPoints = new BitSet();
            foreach (var (tgt, surfaceIndex) in ring)
            {
                var edge = new OrientedEdge() { Source = src, Target = tgt };
                if (contourEdges.Remove(edge))
                {
                    contourPoints.Remove(tgt);
                    contourPoints.Remove(src);
                }
                else
                {
                    contourEdges.Add(edge.Flipped);
                    newPoints.Add(src);
                    newPoints.Add(tgt);
                }
                src = tgt;
            }
            contourPoints.UnionWith(newPoints);
            rings.RemoveAt(i);
            i--;
        }

        // Offene Ringe werden neues Surface
        foreach (var ring in rings)
        {

            int src = ring[^1].Vertex;
            var contourPoints = new BitSet();
            var contourEdges = new HashSet<OrientedEdge>(ring.Count);
            var points = new List<Vector256<double>>(ring.Count);
            foreach (var (tgt, surfaceIndex) in ring)
            {
                var edge = new OrientedEdge() { Source = tgt, Target = src };
                contourEdges.Add(edge);
                src = tgt;
                if(contourPoints.Add(src))
                    points.Add(pointSpan[src]);
            }
            var planePoints = CollectionsMarshal.AsSpan(points);
            if (!IPlane.TryCreate(PlaneKind.General, Precision, planePoints, out var plane) || plane is null)
            {
                return false;
            }
            var area = VectorExtensions.CalculatePolygonArea(planePoints, plane.Normal);
            var newSurfaceId = NewSurfaceId();
            SurfaceGmlIds.Add(newSurfaceId);
            SurfaceTypes.Add(SurfaceType.Roof);
            SurfaceAttributes.Add([]);
            SurfaceErrors.Add(SurfaceError.None);
            SurfaceCorrections.Add(SurfaceCorrection.NewSurface);
            SurfaceTriangleIndices.Add([]); // Wird später gefüllt, wenn die Dreiecksvermaschung stattfindet
            SurfacePlanes.Add(plane!);
            var contour = new SurfaceContour(contourPoints, contourEdges, area);
            SurfaceContours.Add(contour);
        }

        return edges.Count == 0;

        //// search vertices of free edges and add their incident edges
        //var openVertices = new Dictionary<int, List<SortItem>>(VertexCount);
        //foreach (var (edge, surfaceIdx) in edges)
        //{
        //    if (!openVertices.TryGetValue(edge.Source, out var list))
        //    {
        //        list = new List<SortItem>(2);
        //        openVertices.Add(edge.Source, list);
        //    }
        //    list.Add(new SortItem(edge.Target, surfaceIdx, false));
        //    if (!openVertices.TryGetValue(edge.Target, out list))
        //    {
        //        list = new List<SortItem>(2);
        //        openVertices.Add(edge.Target, list);
        //    }
        //    list.Add(new SortItem(edge.Source, surfaceIdx, true));
        //}

        //return openVertices.Count == 0;

        //// sort the incident (in/out) half-edges of each vertex in CCW order
        //// and group collinear edges together (sorted by length)
        //var openVerticesGrouped = new Dictionary<int, List<CollinearEdgeGroup>>(openVertices.Count);
        //foreach (var (src, list) in openVertices)
        //{
        //    if (list.Count < 2)
        //    {
        //        return false;
        //    }
        //    var edgeGroups = ProcessAndGroupEdges(src, list);
        //    openVerticesGrouped.Add(src, edgeGroups);
        //}

        //return true;


    }

    private struct SortItem(int tgt, int surfaceIdx, bool reverse)
    {
        public void Set(double x, double y)
        {
            XY = VectorExtensions.Normalize(x, y, out Length);
            N = XY.Perp();
        }

        public int Target = tgt;
        public int SurfaceIdx = surfaceIdx;
        public bool Reverse = reverse;
        public Vector128<double> XY = Vector128<double>.Zero;
        public Vector128<double> N = Vector128<double>.Zero;
        public double Length = 0;
    }

    private class CollinearEdgeGroup
    {
        public int OriginIdx;

        // Die längste Kante liefert immer die stabilste Basis-Richtung
        public SortItem LastItem => Edges[^1];

        public double LastLengthSq => LengthsSq[^1];

        // Die Kanten in dieser Gruppe, strikt nach Abstand (Länge) sortiert
        public List<SortItem> Edges;

        public List<double> LengthsSq;

        public CollinearEdgeGroup(int originIdx, SortItem initialItem, ReadOnlySpan<Vector256<double>> points)
        {
            OriginIdx = originIdx;
            Edges = new List<SortItem>(2) { initialItem };
            var diff = points[initialItem.Target] - points[originIdx];
            LengthsSq = [Vector256.Dot(diff, diff)];
        }

        public bool AddCollinearItem(in Precision precision, in SortItem item, ReadOnlySpan<Vector256<double>> points)
        {
            if (!points[item.Target].IsCollinearExtendedSq(precision, points[OriginIdx], points[LastItem.Target], LastLengthSq, out double pointLengthSq, out bool swapped))
            {
                return false;
            }
            // Kante gehört in diese Gruppe.
            if (swapped)
            {
                Edges.Add(item);
                LengthsSq.Add(pointLengthSq);
            }
            else
            {
                int insertIdx = 0;
                while (insertIdx < Edges.Count)
                {
                    double currentLen = LengthsSq[insertIdx];
                    if (pointLengthSq < currentLen) break;
                    insertIdx++;
                }
                Edges.Insert(insertIdx, item);
            }
            return true;
        }
    }

    //private const double Epsilon = 1e-12; // Schützt vor ungenauen Determinanten bei fast identischen Winkeln

    //private List<CollinearEdgeGroup> ProcessAndGroupEdges(int src, List<SortItem> list)
    //{
    //    if (list.Count == 0) return [];

    //    // 1. Akkumulation der Normale via nativer SIMD-Befehle
    //    var nrm = Vector256<double>.Zero;
    //    foreach (var item in list)
    //    {
    //        var plane = SurfacePlanes[item.SurfaceIdx];
    //        nrm = Vector256.FusedMultiplyAdd(plane.Normal, Vector256.Create(plane.Weight), nrm);
    //    }

    //    // 2. Basisvektoren der Ebene bestimmen
    //    var srcP = Points[src];
    //    nrm = nrm.Normalize();
    //    nrm.CreateOrthonormalBasis(out var uAxis, out var vAxis);

    //    // 3. Allokationsfreier Speicher aus dem Pool
    //    Span<SortItem> sortedItems = CollectionsMarshal.AsSpan(list);

    //    for (int i = 0; i < sortedItems.Length; i++)
    //    {
    //        ref var item = ref sortedItems[i];
    //        var dir = Points[item.Target] - srcP;

    //        // Reine SIMD-Projektion (Skalarprodukt)
    //        double x = Vector256.Dot(dir, uAxis);
    //        double y = Vector256.Dot(dir, vAxis);
    //        item.Set(x, y);
    //    }

    //    // 4. Widerspruchsfreier Sortier-Comparer
    //    sortedItems.Sort((a, b) =>
    //    {
    //        // Exakte Halbraum-Klassifizierung
    //        bool aUp = a.XY[1] > 0 || (a.XY[1] == 0 && a.XY[0] >= 0);
    //        bool bUp = b.XY[1] > 0 || (b.XY[1] == 0 && b.XY[0] >= 0);

    //        if (aUp != bUp) return aUp ? -1 : 1;

    //        // 2D-Determinante für relative CCW-Lage
    //        double det = Vector128.Dot(a.N, b.XY);

    //        if (det > Epsilon) return -1;
    //        if (det < -Epsilon) return 1;

    //        // Verhindert ein "Springen" naheliegender Punkte
    //        if (Math.Abs(a.Length - b.Length) > Epsilon)
    //        {
    //            return a.Length.CompareTo(b.Length);
    //        }

    //        // Absolut konsistenter Fallback über die ID (Garantiert strenge schwache Ordnung)
    //        return a.Target.CompareTo(b.Target);
    //    });

    //    // SCHRITT 2: Kollineare Kanten in Gruppen zusammenfassen
    //    var groupedEdges = new List<CollinearEdgeGroup>(sortedItems.Length);
    //    var pointsSpan = CollectionsMarshal.AsSpan(Points);
    //    foreach (var item in sortedItems)
    //    {
    //        bool matched = false;

    //        // Da wir im Uhrzeigersinn sortiert haben, müssen wir meistens nur 
    //        // die letzte Gruppe prüfen. Zur absoluten Sicherheit prüfen wir die bestehenden Gruppen.
    //        for (int i = groupedEdges.Count - 1; i >= 0; i--)
    //        {
    //            var group = groupedEdges[i];
    //            if (group.AddCollinearItem(Precision, item, pointsSpan))
    //            {
    //                matched = true;
    //                break;
    //            }
    //        }

    //        if (!matched)
    //        {
    //            // Neue Richtungsgruppe aufmachen
    //            var newGroup = new CollinearEdgeGroup(src, item, pointsSpan);
    //            groupedEdges.Add(newGroup);
    //        }
    //    }

    //    return groupedEdges;
    //}

    #endregion

    #region Helpers

    //private bool CleanUpUsedPoints(out Vector256<double> min, out Vector256<double> max, out int triangleCount)
    //{
    //    min = Vector256.Create(double.PositiveInfinity);
    //    max = Vector256.Create(double.NegativeInfinity);
    //    var usedPoints = new FastBitSet.Builder(Points.Count);
    //    triangleCount = 0;
    //    for (int i = 0; i < SurfaceErrors.Count; i++)
    //    {
    //        if (SurfaceErrors[i] != SurfaceError.None)
    //        {
    //            continue;
    //        }
    //        var surfacePatch = SurfacePatches[i];
    //        if (surfacePatch.PointIndices.Length < 3)
    //        {
    //            SurfaceErrors[i] = SurfaceError.InvalidTopology;
    //            continue;
    //        }
    //        triangleCount += surfacePatch.PointIndices.Length / 3;
    //        foreach (var index in surfacePatch.PointIndices)
    //        {
    //            usedPoints.Add(index);
    //        }
    //    }
    //    int[] mapping = new int[Points.Count];
    //    int newIndex = 0;
    //    for (int i = 0; i < Points.Count; i++)
    //    {
    //        if (usedPoints.Contains(i))
    //        {
    //            var p = Points[i];
    //            min = Vector256.Min(min, p);
    //            max = Vector256.Max(max, p);
    //            mapping[i] = newIndex;
    //            Points[newIndex++] = p;
    //        }
    //        else
    //        {
    //            mapping[i] = -1;
    //        }
    //    }
    //    Points.RemoveRange(newIndex, Points.Count - newIndex);
    //    foreach (var surfacePatch in SurfacePatches)
    //    {
    //        surfacePatch.RemapPointIndices(mapping);
    //    }
    //    return Points.Count > 5 && triangleCount > 7;
    //}

    private bool MergeSurfaces()
    {
        int surfaceCount = SurfaceCount;

        for (int si = surfaceCount - 1; si > 0; si--)
        {
            if (SurfaceErrors[si] != SurfaceError.None)
                continue;
            var typeI = SurfaceTypes[si];
            var planeI = SurfacePlanes[si];
            var contourI = SurfaceContours[si];
            for (int sj = 0; sj < si; sj++)
            {
                var contourJ = SurfaceContours[sj];
                var planeJ = SurfacePlanes[sj];
                if (SurfaceErrors[sj] != SurfaceError.None
                    || typeI != SurfaceTypes[sj]
                    || !contourJ.IsConnected(contourI)
                    || planeI.DiHedralAngleCosTo(planeJ) < 0.7071)
                {
                    continue;
                }

                // Vereinigte Punktmenge beider Contours: die globale Punktliste ist
                // dedupliziert, gemeinsame Kantenpunkte zählen damit genau einmal
                var unionIndices = new BitSet(VertexCount);
                unionIndices.UnionWith(contourI.PointIndices);
                unionIndices.UnionWith(contourJ.PointIndices);
                var unionPoints = new Vector256<double>[unionIndices.Count];
                var pointSpan = CollectionsMarshal.AsSpan(Points);
                int write = 0;
                foreach (int pi in unionIndices)
                {
                    unionPoints[write++] = pointSpan[pi];
                }

                if (!planeI.TryMerge(Precision, planeJ, unionPoints, out var mergedPlane)
                    || mergedPlane == null)
                {
                    continue;
                }
                var ti = planeI.NormalDot(mergedPlane) < 0? contourI.InvertedOrientation() : contourI;
                var tj = planeJ.NormalDot(mergedPlane) < 0? contourJ.InvertedOrientation() : contourJ;

                if (!TryMergeSurfacePair(si, sj,
                    ti, tj, mergedPlane))
                {
                    if (Errors != BuildingPartError.None)
                    {
                        return false;
                    }
                    continue;
                }

#if false
                Console.WriteLine("Merged surface {0} into surface {1} during adjustment.", SurfaceGmlIds[si], SurfaceGmlIds[sj]);
#endif
                break;
            }
        }

        return true;
    }

    private static void CompactMergedSurfaceVertices(
        List<Vector256<double>> vertices3d,
        List<int> localToGlobal,
        List<int> ringIndices)
    {
        int vertexCount = vertices3d.Count;
        int[] indexMapping = new int[vertexCount];
        Array.Fill(indexMapping, -1);

        foreach (var index in ringIndices)
        {
            indexMapping[index] = 1;
        }

        int newVertexCount = 0;
        for (int i = 0; i < vertexCount; i++)
        {
            if (indexMapping[i] == -1)
            {
                continue;
            }

            indexMapping[i] = newVertexCount;
            if (i != newVertexCount)
            {
                vertices3d[newVertexCount] = vertices3d[i];
                localToGlobal[newVertexCount] = localToGlobal[i];
            }

            newVertexCount++;
        }

        if (newVertexCount == vertexCount)
        {
            return;
        }

        vertices3d.RemoveRange(newVertexCount, vertexCount - newVertexCount);
        localToGlobal.RemoveRange(newVertexCount, localToGlobal.Count - newVertexCount);

        var span = CollectionsMarshal.AsSpan(ringIndices);
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = indexMapping[span[i]];
        }
    }

    private string NewSurfaceId()
    {
        var baseId = SurfaceGmlIds.Count > 0 ? SurfaceGmlIds[0] : $"Face_{BuildingGmlId}_";
        int lastUnderscore = baseId.LastIndexOf('_');
        return $"{baseId[..lastUnderscore]}_new_{SurfaceGmlIds.Count+1}";
    }

    public bool WriteObj(string? directoryPath = null, string? suffix = null)
    {
        if (Points.Count == 0 || SurfaceGmlIds.Count == 0)
        {
            return false;
        }

        string id = $"{BuildingGmlId}{(string.IsNullOrEmpty(GmlId) ? "" : $"_{GmlId}")}";
        var filename = $"{id}{(string.IsNullOrEmpty(suffix) ? "_buildingPartSolid" : $"_{suffix}")}.obj";
        var filePath = string.IsNullOrEmpty(directoryPath) ? filename : Path.Combine(directoryPath, filename);

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
        writer.WriteLine("# BuildingPartHeal contour OBJ export");
        writer.WriteLine($"o {id}");

        var culture = CultureInfo.InvariantCulture;
        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i];
            writer.Write("v ");
            writer.Write(p[0].ToString(culture));
            writer.Write(' ');
            writer.Write(p[1].ToString(culture));
            writer.Write(' ');
            writer.WriteLine(p[2].ToString(culture));
        }

        for (int surfaceIndex = 0; surfaceIndex < SurfaceTriangleIndices.Count; surfaceIndex++)
        {
            if (SurfaceErrors[surfaceIndex] != SurfaceError.None
                || SurfaceTriangleIndices[surfaceIndex].Length < 3)
            {
                continue;
            }

            var pointIndices = SurfaceTriangleIndices[surfaceIndex].AsSpan();

            string surfaceName = surfaceIndex < SurfaceGmlIds.Count
                ? SurfaceGmlIds[surfaceIndex]
                : $"Surface_{surfaceIndex}";
            string surfaceType = surfaceIndex < SurfaceTypes.Count
                ? SurfaceTypes[surfaceIndex].ToString()
                : "Surface";

            writer.WriteLine();
            writer.WriteLine($"g {surfaceType}_{surfaceName}");
            for (int i = 0; i < pointIndices.Length; i += 3)
            {
                int a = pointIndices[i] + 1;
                int b = pointIndices[i + 1] + 1;
                int c = pointIndices[i + 2] + 1;
                writer.Write("f ");
                writer.Write(a);
                writer.Write(' ');
                writer.Write(b);
                writer.Write(' ');
                writer.WriteLine(c);
                writer.Write("l ");
                writer.Write(a);
                writer.Write(' ');
                writer.Write(b);
                writer.Write(' ');
                writer.Write(c);
                writer.Write(' ');
                writer.WriteLine(a);
            }
        }

        return true;
    }

    #endregion
}

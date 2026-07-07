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

/// <summary>
/// Zentrale Heilungs-Pipeline: baut aus einem (potenziell fehlerhaften) <see cref="BuildingPart"/>
/// ein geschlossenes, planares Solid auf. Partial class über drei Dateien: <c>BuildingPartSolid.cs</c>
/// (Konstruktion, <see cref="TryHeal"/>-Einstiegspunkt, Loch-/Orientierungs-Rekonstruktion),
/// <c>.Surface.cs</c> (Ebenen-Merge, Vertex-Neuberechnung bei mehreren beteiligten Ebenen) und
/// <c>.Export.cs</c> (Aufbau des finalen, geheilten <see cref="BuildingPart"/>).
/// Alle Punkte werden intern relativ zu <see cref="Anchor"/> gespeichert, um bei großen
/// UTM-artigen Absolutkoordinaten numerische Stabilität in der Geometrie-Pipeline zu erhalten.
/// </summary>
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

    /// <param name="anchor">
    /// Koordinatenursprung für alle internen Punkte (= globalMin aus der Deduplizierung).
    /// Alle Einträge in <see cref="Points"/> sind relativ zu diesem Wert gespeichert;
    /// bei der Ausgabe wird er wieder addiert.
    /// </param>
    private BuildingPartSolid(in Precision precision, int cityGmlFileSqlId, int buildingSqlId,
        BuildingPart buildingPart, Vector256<double> anchor)
    {
        Precision = precision;
        CityGmlFileSqlId = cityGmlFileSqlId;
        BuildingSqlId = buildingSqlId;
        BuildingGmlId = buildingPart.BuildingGmlId;
        GmlId = buildingPart.PartGmlId;
        Errors = BuildingPartError.None;

        int surfaceCapacity = buildingPart.Surfaces.Length;

        // Anchor = globales Minimum aus der upfront-Deduplizierung (wird in TryHeal gesetzt).
        // Alle Points werden relativ dazu gespeichert; beim Export wird Anchor addiert.
        Anchor = anchor;

        // Capacity wird in TryHeal nach Kenntnis der tatsächlichen unique-Point-Anzahl gesetzt.
        Points = [];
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
    /// Versucht, ein <see cref="BuildingPart"/> zu einem geschlossenen, planaren Solid zu heilen.
    /// Ablauf: (1) alle Rohpunkte sämtlicher Surfaces sammeln, (2) global über das ganze
    /// BuildingPart deduplizieren, (3) jede Surface einzeln in eine 2D-Ebenen-Topologie überführen
    /// (<see cref="SurfaceBuilder.TryAddSurface"/>), (4) benachbarte koplanare Surfaces
    /// zusammenführen (<see cref="MergeSurfaces"/>), (5) Löcher schließen und Surfaces konsistent
    /// orientieren (<see cref="FindHolesAndOrientSurfaces"/>), (6) Vertices an Stellen mit mehreren
    /// beteiligten Ebenen neu berechnen (<see cref="RecalculatePoints"/>), (7) das finale,
    /// geheilte <see cref="BuildingPart"/> aufbauen (<see cref="TryCreateHealedBuildingPart"/>).
    /// Jeder Schritt kann sauber fehlschlagen (<c>false</c>) statt zu werfen; zusätzlich fängt ein
    /// äußeres <c>try/catch</c> auch unerwartete Exceptions ab, damit ein einzelnes fehlerhaftes
    /// BuildingPart nie die Verarbeitung weiterer Gebäude verhindert.
    /// </summary>
    /// <returns><c>true</c>, wenn die Heilung gelang; <paramref name="healedBuildingPart"/> enthält dann
    /// ein neues <see cref="BuildingPart"/> mit den geheilten Surfaces, sonst das unveränderte Original.</returns>
    public static bool TryHeal(in Precision precision, int cityGmlFileSqlId, int buildingSqlId, BuildingPart buildingPart, out BuildingPart healedBuildingPart)
    {
        healedBuildingPart = buildingPart;
        try
        {
            if (buildingPart.BuildingPartErrors != BuildingPartError.None)
            {
                return false;
            }

            var surfaces = buildingPart.Surfaces;

            // ----------------------------------------------------------------
            // Phase 1: Alle Rohpunkte sämtlicher Surfaces (inkl. fehlerhafter
            //          Polygone und Ringe) in einem flachen Puffer sammeln.
            //          Pro Surface wird der Startoffset im Puffer gemerkt, damit
            //          TryAddSurface später über das globale Mapping zugreifen kann.
            // ----------------------------------------------------------------
            var allRawPoints = new List<Vector256<double>>(buildingPart.PointCount);
            var surfacePointOffsets = new int[surfaces.Length];
            for (int si = 0; si < surfaces.Length; si++)
            {
                surfacePointOffsets[si] = allRawPoints.Count;
                foreach (var polygon in surfaces[si].Polygons)
                    foreach (var ring in polygon.LinearRings)
                        foreach (var point in ring.Points)
                            allRawPoints.Add(point);
            }

            // ----------------------------------------------------------------
            // Phase 2: Globale Deduplizierung aller Rohpunkte.
            //          globalMin wird als Anchor verwendet – alle Points werden
            //          relativ dazu gespeichert, was spätere Berechnungen
            //          (Ebenenanpassung, Projektion) numerisch stabilisiert.
            // ----------------------------------------------------------------
            if (!Deduplication.Deduplicate3d(
                    CollectionsMarshal.AsSpan(allRawPoints),
                    precision.Decimals, precision.PointThreshold,
                    out var globalMin, out _, out var uniquePoints, out var mapping))
            {
                return false;
            }

            // ----------------------------------------------------------------
            // Phase 3: BuildingPartSolid aufbauen.
            //          Points werden mit allen einzigartigen Punkten relativ zu
            //          globalMin vorbelegt. TryAddSurface greift über mapping[]
            //          direkt auf diese vor-dedupizierten Punkte zu.
            // ----------------------------------------------------------------
            var buildingPartSolid = new BuildingPartSolid(
                precision, cityGmlFileSqlId, buildingSqlId, buildingPart, globalMin);

            // Kapazität: vorhandene unique-Punkte + geschätzte Anzahl rückprojizierter Surface-Punkte
            buildingPartSolid.Points.Capacity = uniquePoints.Length;
            foreach (var p in uniquePoints)
                buildingPartSolid.Points.Add(p - globalMin);

            // ----------------------------------------------------------------
            // Phase 4: Surfaces einzeln auswerten.
            //          TryAddSurface baut vertices3d nicht mehr aus Rohpunkten,
            //          sondern schlägt die globalMin-relativen Punkte über das
            //          Mapping nach – ohne erneuten Anchor-Abzug.
            // ----------------------------------------------------------------
            int validGroundSurfaces = 0, validRoofSurfaces = 0, validWallSurfaces = 0;
            for (int si = 0; si < surfaces.Length; si++)
            {
                var surface = surfaces[si];
#if false
                int count = buildingPartSolid.Points.Count;
                Console.Write("Processing surface {0} of type {1} with {2} polygons and {3} points. ", surface.GmlId, surface.SurfaceType, surface.Polygons.Length, surface.PointCount);
#endif
                if (SurfaceBuilder.TryAddSurface(buildingPartSolid, surface, mapping, surfacePointOffsets[si]))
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

    #region Find Holes

    /// <summary>
    /// Fügt die einzeln aufgebauten Surface-Contouren zu einem zusammenhängenden, korrekt
    /// orientierten Solid zusammen: startet bei einer Ground-Fläche und läuft über gemeinsame
    /// Kanten zu Wänden und Roofs (Reihenfolge Wall → Ground → Roof, siehe Kommentar unten, weil
    /// Grounds nur über Walls erreichbar sind). Übrig bleibende, nicht direkt gematchte
    /// Randkanten werden über <see cref="RingFinder.TryExtractSafeRings"/> zu Ringen
    /// zusammengesetzt und entweder bestehenden Surfaces zugeordnet oder als neue
    /// Roof-Surfaces (echte Löcher) angelegt. Befüllt außerdem <see cref="PointSurfaces"/>
    /// (welche Surfaces an welchem Vertex zusammentreffen), die Grundlage für
    /// <see cref="RecalculatePoints"/>.
    /// </summary>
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
            // orderedPoints in Ring-Umlaufreihenfolge — CalculatePolygonArea benötigt
            // die Polygonreihenfolge, nicht die (sortierte) BitSet-Reihenfolge
            var orderedPoints = new List<Vector256<double>>(ring.Count);
            foreach (var (tgt, surfaceIndex) in ring)
            {
                var edge = new OrientedEdge() { Source = tgt, Target = src };
                contourEdges.Add(edge);
                src = tgt;
                if (contourPoints.Add(src))
                    orderedPoints.Add(pointSpan[src]);
            }

            if (!IPlane.TryCreate(PlaneKind.General, Precision, pointSpan, contourPoints, out var plane) || plane is null)
            {
                return false;
            }

            var area = VectorExtensions.CalculatePolygonArea(CollectionsMarshal.AsSpan(orderedPoints), plane.Normal);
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
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Führt paarweise benachbarte, gleichartige (Ground/Ground, Wall/Wall, Roof/Roof) und
    /// annähernd koplanare Surfaces (Diederwinkel-Cosinus ≥ 0.7071, d. h. ≤ 45°) zu einer
    /// gemeinsamen Surface zusammen. Reduziert künstlich in mehrere Flächen aufgeteilte, in
    /// Wirklichkeit zusammenhängende Fassaden-/Dachteile auf eine Surface, bevor Löcher/Ränder
    /// bestimmt werden.
    /// </summary>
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

                // Index-basierter Merge: Kandidaten werden intern aus den
                // PointIndices/OutlierIndices beider Planes aufgebaut.
                var pointSpan = CollectionsMarshal.AsSpan(Points);
                if (!planeI.TryMerge(Precision, pointSpan, planeJ, out var mergedPlane)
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

    /// <summary>Erzeugt eine GmlId für eine neu entstandene (z. B. aus einem geschlossenen Restring gebildete) Surface, abgeleitet vom Präfix der ersten echten Surface-GmlId.</summary>
    private string NewSurfaceId()
    {
        var baseId = SurfaceGmlIds.Count > 0 ? SurfaceGmlIds[0] : $"Face_{BuildingGmlId}_";
        int lastUnderscore = baseId.LastIndexOf('_');
        return $"{baseId[..lastUnderscore]}_new_{SurfaceGmlIds.Count+1}";
    }

    /// <summary>
    /// Debug-Export: schreibt den aktuellen internen Solid-Zustand (bereits dreiecksvermascht via
    /// <see cref="SurfaceTriangleIndices"/>) als Wavefront-OBJ, unabhängig davon ob die Heilung
    /// letztlich erfolgreich war. Anders als <see cref="BuildingPart.WriteObj"/> (der das fertige,
    /// öffentliche Domänenobjekt exportiert) arbeitet dies direkt auf den internen Listen und wird
    /// nur über die auskommentierten <c>DumpFailedDebugState</c>-Aufrufe in <see cref="TryHeal"/> aktiviert.
    /// </summary>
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

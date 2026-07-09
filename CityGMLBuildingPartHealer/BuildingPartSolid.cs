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
            // Phase 4: Surfaces zweiphasig auswerten (siehe SurfaceBuilder): zuerst für ALLE
            //          Surfaces die Rohring-Daten sammeln (TryCollectRawSurface, liest nur, hängt
            //          nichts an Points an), danach für jede erfolgreich gesammelte Surface die
            //          eigentliche Reparatur (TryRepairSurface). Verhaltensneutral gegenüber der
            //          früheren Einzelschleife (Phase 1 einer Surface liest nie Punkte, die eine
            //          ANDERE Surface in ihrer Phase 2 neu angehängt hat) — schafft die Grundlage
            //          für ein früh, direkt aus den Rohringen gebautes HalfEdgeMesh (unten, rein
            //          additiv/DEBUG).
            // ----------------------------------------------------------------
            var rawSurfaceData = new SurfaceBuilder.RawSurfaceData?[surfaces.Length];
            for (int si = 0; si < surfaces.Length; si++)
            {
                if (SurfaceBuilder.TryCollectRawSurface(buildingPartSolid, surfaces[si], mapping, surfacePointOffsets[si], out var data))
                {
                    rawSurfaceData[si] = data;
                }
            }

#if DEBUG
            // Fundament-Schritt "Design Break" (siehe Plan): Halbkantenmesh direkt aus den
            // Rohringen, VOR jeder Surface-lokalen Reparatur — rein additiv, ohne Einfluss auf
            // Reparatur oder Heilungsergebnis. Dient nur dem Nachweis, dass die Rohtopologie sauber
            // aufgebaut werden kann, als Grundlage für eine spätere T-Junction-Auflösung.
            if (HalfEdgeMesh.TryBuildFromRawRings(
                    rawSurfaceData, buildingPartSolid.Points.Count, out _, out var rawMeshStats))
            {
                HalfEdgeMesh.RawMeshDiagnostics.Accumulate(rawMeshStats);
            }
#endif

            int validGroundSurfaces = 0, validRoofSurfaces = 0, validWallSurfaces = 0;
            for (int si = 0; si < surfaces.Length; si++)
            {
                if (rawSurfaceData[si] is not { } data)
                    continue;

                var surface = surfaces[si];
                if (SurfaceBuilder.TryRepairSurface(buildingPartSolid, surface, data))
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
                }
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

    // FindHolesAndOrientSurfaces und ihre Hilfsmethoden wurden nach BuildingPartSolid.Orientation.cs
    // ausgelagert (Adjazenzgraph + BFS-Paritätspropagation statt gierigem, ordnungsabhängigem Walk).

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

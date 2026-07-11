using CityGMLBuildingPartHealer.Topology2D.Core;
using CityGMLBuildingPartHealer.Topology2D.Indexed;

using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;


/// <summary>
/// Bindeglied zwischen den 2D-projizierten Rohpunkten einer Surface und der Index-basierten
/// constrained Delaunay-Triangulation (<see cref="Triangulation"/>): baut die Triangulation auf,
/// klassifiziert Faces per Winding-Number (löst so auch Löcher/Selbstüberschneidungen der
/// Eingabepolygone auf) und liefert die bereinigte Randkontur bzw. die finale Triangulierung zurück.
/// </summary>
public static class SurfaceCheck
{
    /// <summary>
    /// Baut aus den Eingabe-Randkanten eine bereinigte Polygon-Contour auf (Triangulation +
    /// Constraint-Einfügung + Winding-Number-Klassifizierung + Kollinear-Bereinigung, siehe
    /// <see cref="TryFastPath"/>).
    /// Die Ausgabe-Contour referenziert die globalen Punktindizes aus
    /// <paramref name="allPoints3d"/>; nur Punkte, die dort (noch) nicht existieren
    /// (z. B. Schnittpunkte), werden über <paramref name="newPoints"/> zurückgegeben
    /// und sind ab <c>allPoints3d.Length</c> fortlaufend indiziert.
    /// </summary>
    internal static bool TryCreatePolygonPatch(
        string surfaceId,
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> allPoints3d,
        Vector128<double> min, Vector128<double> max,
        ReadOnlySpan<Vector128<double>> inputPoints,
        ReadOnlySpan<OrientedEdge> inputBoundaryEdges,
        out Vector256<double>[] newPoints,
        out SurfaceContour? outputBoundary,
        out TriangulationTopology? topology,
        out SurfaceError surfaceErrors)
    {
        surfaceErrors = SurfaceError.None;
        if (inputPoints.Length < 3 || inputBoundaryEdges.Length < 3)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failure;
        }

        if (!Triangulation.TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance))
        {
            surfaceErrors = SurfaceError.InvalidTopology;
            goto Failure;
        }

        if (TryFastPath(precision, surfacePlane, allPoints3d, min, scaleToInteger, scaleToDouble,
                deduplicationTolerance, inputPoints, inputBoundaryEdges, doUnion: false,
                out newPoints, out outputBoundary, out topology))
        {
            surfaceErrors = SurfaceError.None;
            return true;
        }

        surfaceErrors = SurfaceError.InvalidTopology;
    Failure:
        newPoints = [];
        outputBoundary = null;
        topology = null;
        return false;
    }

    /// <summary>
    /// Kernpfad der Contour-Rekonstruktion: baut die unconstrained Delaunay-Triangulation
    /// der Eingabepunkte array-basiert auf (<see cref="Triangulation.TryCreate"/>), fügt alle
    /// Randkanten ein (<see cref="Triangulation.TryConstrainSegmentSnapped"/> — primär flip-basiert,
    /// bei einem echten Kantenschnitt mit bereits fixierten Kanten per Snap-Rounding: Schnittpunkt
    /// aufs Integer-Gitter runden und als echten Vertex einfügen) und liest bei Erfolg die
    /// Randkontur direkt aus den Arrays (<see cref="Triangulation.TryGetBoundaryContour"/>).
    /// Bricht irgendein Schritt ab — ein Guard im Snap-Rounding trippt, der Ringexport findet
    /// keine eindeutige Komponente — liefert diese Methode <c>false</c>, ohne einen Teilzustand
    /// zurückzugeben; der Aufrufer verwirft die Surface dann als nicht heilbar (dies ist seit der
    /// Entfernung der DCEL-<c>Partition</c>-Klasse der einzige Pfad, kein Fallback mehr vorhanden).
    /// Für den Union-Fall
    /// (<see cref="TryMergePolygonEdges"/>) reicht <paramref name="doUnion"/> die dort strengere
    /// Eindeutigkeits-Prüfung (keine gemischten Winding-Number-Vorzeichen) an
    /// <see cref="Triangulation.TryGetBoundaryContour"/> durch.
    /// </summary>
    private static bool TryFastPath(
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> allPoints3d,
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        Vector128<double> scaleToDouble,
        double deduplicationTolerance,
        ReadOnlySpan<Vector128<double>> inputPoints,
        ReadOnlySpan<OrientedEdge> inputBoundaryEdges,
        bool doUnion,
        out Vector256<double>[] newPoints,
        out SurfaceContour? outputBoundary,
        out TriangulationTopology? topology)
    {
        newPoints = [];
        outputBoundary = null;
        topology = null;
#if DEBUG
        var diagnostics = doUnion ? FastPathDiagnostics.Union : FastPathDiagnostics.Patch;
#endif

        if (!Triangulation.DeduplicateAndSortFirstFace(inputPoints, min, scaleToInteger, deduplicationTolerance,
                out var uniqueGridPoints, out var mapping))
        {
#if DEBUG
            diagnostics.DedupFail++;
#endif
            return false;
        }

        if (!Triangulation.TryCreate(uniqueGridPoints, out var triangulation) || triangulation is null)
        {
#if DEBUG
            diagnostics.CreateFail++;
#endif
            return false;
        }

        foreach (var edge in inputBoundaryEdges)
        {
            if (!triangulation.TryConstrainSegmentSnapped(mapping[edge.Source], mapping[edge.Target]))
            {
#if DEBUG
                diagnostics.ConstrainFail++;
#endif
                return false;
            }
        }

        if (!triangulation.TryGetBoundaryContour(precision, min, scaleToDouble, doUnion,
                out var usedVertices, out var boundaryEdges, out double area)
            || usedVertices.Count < 3 || boundaryEdges.Length < 3)
        {
#if DEBUG
            diagnostics.ContourFail++;
#endif
            return false;
        }

        MapVertexIndicesToGlobal(precision, surfacePlane, allPoints3d, triangulation.Points, min, scaleToDouble,
            usedVertices, boundaryEdges, out newPoints, out var contourPointIndices, out var contourEdges,
            out var vertexToGlobal);

        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges, area);

        // Ganz seltener Randfall: ein Triangulation-Vertex, der von keiner boundary-klassifizierten
        // Kante berührt wird (z. B. ein durch die Winding-Number-Klassifizierung komplett verworfener
        // Eingabepunkt), hat keine globale Zuordnung (-1). ExportTopology braucht eine VOLLSTÄNDIGE
        // Abbildung (jedes Dreieck kann jeden Vertex referenzieren) — in diesem Fall bleibt topology
        // bewusst null statt eine unvollständige Map zu exportieren (rein additiv/diagnostisch, kein
        // Einfluss auf outputBoundary).
        bool complete = true;
        foreach (int v in vertexToGlobal)
        {
            if (v < 0) { complete = false; break; }
        }
        if (complete)
        {
            topology = triangulation.ExportTopology(vertexToGlobal);
        }
#if DEBUG
        else
        {
            TopologyExportDiagnostics.IncompleteVertexMap++;
        }
#endif
#if DEBUG
        diagnostics.Success++;
#endif
        return true;
    }

#if DEBUG
    /// <summary>
    /// Temporäre Batch-Diagnose (Design Break „Triangulations-Endspiel", Schritt T1): wie oft
    /// <see cref="TryFastPath"/> aus dem Patch-Fall KEIN <see cref="TriangulationTopology"/> exportiert,
    /// weil die Vertex→global-Abbildung unvollständig war.
    /// </summary>
    public static class TopologyExportDiagnostics
    {
        public static int IncompleteVertexMap;

        public static void PrintSummary()
        {
            Console.WriteLine("=== SurfaceCheck TriangulationTopology Export Diagnostics ===");
            Console.WriteLine($"  Unvollständige Vertex-Map (kein Topology-Export): {IncompleteVertexMap}");
        }
    }

    /// <summary>
    /// Temporäre Batch-Diagnose: an welchem Schritt TryFastPath scheitert — getrennt für den
    /// Patch-Fall (<see cref="TryCreatePolygonPatch"/>) und den Union-Fall
    /// (<see cref="TryMergePolygonEdges"/>).
    /// </summary>
    public sealed class FastPathDiagnostics
    {
        public static readonly FastPathDiagnostics Patch = new("SurfaceCheck.TryFastPath (Patch)");
        public static readonly FastPathDiagnostics Union = new("SurfaceCheck.TryFastPath (Union-Merge)");

        private readonly string _title;
        private FastPathDiagnostics(string title) => _title = title;

        public int DedupFail;
        public int CreateFail;
        public int ConstrainFail;
        public int ContourFail;
        public int Success;

        public static void PrintSummary()
        {
            Patch.Print();
            Union.Print();
        }

        private void Print()
        {
            Console.WriteLine($"=== {_title} Diagnostics ===");
            Console.WriteLine($"  Erfolg: {Success}");
            Console.WriteLine($"  Fehlschlag bei Dedup: {DedupFail}");
            Console.WriteLine($"  Fehlschlag bei Triangulation.TryCreate (initialer unconstrained Aufbau): {CreateFail}");
            Console.WriteLine($"  Fehlschlag bei TryConstrainSegmentSnapped: {ConstrainFail}");
            Console.WriteLine($"  Fehlschlag bei TryGetBoundaryContour: {ContourFail}");
        }
    }
#endif

    /// <summary>
    /// Bildet Vertexindizes der
    /// Index-<see cref="Triangulation"/> (statt <c>SubVertex</c>) auf globale Punktindizes
    /// ab, mit derselben "nächster Punkt in Toleranz sonst neu"-Logik.
    /// </summary>
    private static void MapVertexIndicesToGlobal(
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> allPoints3d,
        ReadOnlySpan<Vector128<long>> gridPoints,
        Vector128<double> min,
        Vector128<double> scaleToDouble,
        BitSet usedVertices,
        ReadOnlySpan<OrientedEdge> boundaryEdges,
        out Vector256<double>[] newPoints,
        out BitSet contourPointIndices,
        out HashSet<OrientedEdge> contourEdges,
        out int[] vertexToGlobal)
    {
        var vertexMap = new int[gridPoints.Length];
        // -1 = kein globaler Punkt zugeordnet (nur für Vertices außerhalb usedVertices möglich, siehe
        // unten — für ExportTopology/TryRehost relevant, für die produktive Kontur irrelevant).
        Array.Fill(vertexMap, -1);
        var newPointsList = new List<Vector256<double>>();
        contourPointIndices = new BitSet();
        var claimed = new BitSet(allPoints3d.Length);
        int offset = allPoints3d.Length;
        double thresholdSq = precision.PointThresholdSquared;

        foreach (int vi in usedVertices)
        {
            var point3d = surfacePlane.ProjectToGlobal(gridPoints[vi].ToGlobalDouble(min, scaleToDouble));

            int pointIndex = -1;
            double bestSq = thresholdSq;
            for (int idx = 0; idx < allPoints3d.Length; idx++)
            {
                var diff = point3d - allPoints3d[idx];
                double distSq = Vector256.Dot(diff, diff);
                if (distSq <= bestSq && !claimed.Contains(idx))
                {
                    bestSq = distSq;
                    pointIndex = idx;
                }
            }

            if (pointIndex < 0)
            {
                pointIndex = offset + newPointsList.Count;
                newPointsList.Add(point3d);
            }
            else
            {
                claimed.Set(pointIndex);
            }

            vertexMap[vi] = pointIndex;
            contourPointIndices.Add(pointIndex);
        }

        contourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
        foreach (var edge in boundaryEdges)
        {
            contourEdges.Add(new OrientedEdge(vertexMap[edge.Source], vertexMap[edge.Target]));
        }

        newPoints = [.. newPointsList];
        vertexToGlobal = vertexMap;
    }

    /// <summary>
    /// Baut die vereinigte Contour zweier bereits gemergter (koplanarer) Surfaces neu über die
    /// Topologie-Pipeline auf (<see cref="TryFastPath"/> mit <c>doUnion=true</c>), damit die
    /// gemeinsame Randkontur wieder eine saubere, einfache Randkurve ist statt einer Vereinigung
    /// zweier sich berührender Polygone.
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

        if (!Triangulation.TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out double deduplicationTolerance))
        {
            goto Failure;
        }

        var edges = new OrientedEdge[surfaceContour.Edges.Count];
        idx = 0;
        foreach (var edge in surfaceContour.Edges)
        {
            edges[idx++] = new OrientedEdge(point3dto2dMapping[edge.Source], point3dto2dMapping[edge.Target]);
        }

        // Wie TryCreatePolygonPatch, nur mit der strengeren Union-Prüfung (doUnion=true: keine
        // gemischten Winding-Number-Vorzeichen); scheitert der Aufbau, unterbleibt der Merge.
        if (TryFastPath(precision, surfacePlane, inputPoints3d, min, scaleToInteger, scaleToDouble,
                deduplicationTolerance, points2d, edges, doUnion: true,
                out newPoints, out outputBoundary, out _))
        {
            return true;
        }

    Failure:
        newPoints = [];
        outputBoundary = null;
        return false;
    }

    /// <summary>
    /// Trianguliert eine bereits fertige <see cref="SurfaceContour"/> innerhalb ihrer lokalen
    /// 2D-Ebene (für den finalen Export als Dreiecksnetz, siehe
    /// <see cref="BuildingPartSolid.TryCreateHealedBuildingPart"/>). Anders als
    /// <see cref="TryCreatePolygonPatch"/> wird hier keine neue Contour rekonstruiert, sondern nur
    /// das bereits feststehende Randpolygon vermascht.
    /// </summary>
    /// <param name="degenerateContour">
    /// <c>true</c>, wenn die Kontur im Toleranzmodell flächenlos ist (ihre Kanten heben sich nach
    /// der Grid-Rasterung vollständig paarweise auf, siehe
    /// <see cref="Triangulation.TryGetInteriorTriangles"/>) — der Aufrufer kann die Surface dann
    /// leer exportieren statt die Heilung des gesamten BuildingParts abzubrechen.
    /// </param>
    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 6 (produktive Nutzung von
    /// <see cref="GlobalTriangleMesh"/>/<see cref="TriangulationTopology"/>), Stufe 6b (Fallback
    /// entfernt): nutzt AUSSCHLIESSLICH die bereits vorhandene, laufend synchron gehaltene
    /// <paramref name="storedTopology"/> (<c>BuildingPartSolid.SurfaceTopologies</c>, durch
    /// <c>RefreshSurfaceGlobalStructures</c> nach jeder Kontur-Mutation aktuell gehalten) per
    /// <see cref="Triangulation.TryRehost"/> (nur Neu-Projektion der Ganzzahl-Koordinaten aus den
    /// AKTUELLEN 3D-Punkten, KEINE erneute Bowyer-Watson-Einfügung/Constraint-Suche). Der frühere,
    /// komplett unabhängige Dynamisch-Pfad (<see cref="GetTrianglesDynamic"/>, weiterhin im Code
    /// vorhanden, aber NICHT mehr aufgerufen) ist bewusst nicht mehr Teil dieser Kette — bewusst in
    /// Kauf genommener Rückschritt für die zuvor per Fallback abgefangenen ~0,4% der Fälle (DDn), bis
    /// dafür ein eigener, auf der gespeicherten Topologie aufbauender Lösungsweg existiert. Ziel:
    /// ein sauberer, einspuriger Pfad als Vorbereitung für das spätere Aufräumen des inzwischen toten
    /// Dynamisch-Codes (siehe <c>plan_iplane_diagnostics_cleanup</c>-Notiz).
    /// </summary>
    internal static bool GetTriangles(
        string surfaceId,
        in Precision precision,
        IPlane surfacePlane,
        SurfaceContour surfaceContour,
        TriangulationTopology? storedTopology,
        ReadOnlySpan<Vector256<double>> inputPoints3d,
        out int[] triangles,
        out bool degenerateContour)
    {
        triangles = [];
        degenerateContour = false;

        if (storedTopology is not null
            && TryGetTrianglesFromStoredTopology(storedTopology, surfacePlane, precision, inputPoints3d,
                out triangles, out degenerateContour))
        {
#if DEBUG
            ExportViaStoredTopologyDiagnostics.Success++;
#endif
            return true;
        }

#if DEBUG
        ExportViaStoredTopologyDiagnostics.Failed++;
#endif
        return false;
    }

    /// <summary>Siehe <see cref="GetTriangles"/>-Doku. Rein lesend, mutiert <paramref name="storedTopology"/> nicht.</summary>
    private static bool TryGetTrianglesFromStoredTopology(
        TriangulationTopology storedTopology,
        IPlane surfacePlane,
        in Precision precision,
        ReadOnlySpan<Vector256<double>> inputPoints3d,
        out int[] triangles,
        out bool degenerateContour)
    {
        triangles = [];
        degenerateContour = false;

        if (!Triangulation.TryRehost(storedTopology, surfacePlane, precision, inputPoints3d,
                out var rehosted, out _, out _) || rehosted is null)
        {
            return false;
        }

        if (!rehosted.TryGetInteriorTriangles(out var localTriangles, out degenerateContour))
        {
            return false;
        }

        var vertexToGlobal = storedTopology.VertexToGlobal;
        triangles = new int[localTriangles.Length];
        for (int i = 0; i < localTriangles.Length; i++)
        {
            triangles[i] = vertexToGlobal[localTriangles[i]];
        }
        return true;
    }

#if DEBUG
    /// <summary>Batch-Diagnose für <see cref="GetTriangles"/> (Design Break „Solid-weite Dreiecksstruktur" Stufe 6b, kein Fallback mehr).</summary>
    public static class ExportViaStoredTopologyDiagnostics
    {
        public static int Success;
        public static int Failed;

        public static void PrintSummary()
        {
            Console.WriteLine("=== SurfaceCheck.GetTriangles ueber gespeicherte Topologie (Design Break Stufe 6b, kein Fallback) ===");
            Console.WriteLine($"  Erfolgreich via GlobalMesh/SurfaceTopologies: {Success}, fehlgeschlagen (kein Fallback mehr): {Failed}");
        }
    }
#endif

    /// <summary>Bisheriger, von jeder gespeicherten Topologie unabhängiger Aufbau (Fallback von <see cref="GetTriangles"/>).</summary>
    private static bool GetTrianglesDynamic(
        in Precision precision,
        IPlane surfacePlane,
        SurfaceContour surfaceContour,
        ReadOnlySpan<Vector256<double>> inputPoints3d,
        out int[] triangles,
        out bool degenerateContour)
    {
        triangles = [];
        degenerateContour = false;

        if (inputPoints3d.Length < surfaceContour.PointIndices.Count
            || surfaceContour.PointIndices.Count < 3
            || surfaceContour.Edges.Count < 3)
        {
            return false;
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

        return Triangulation.TryDetermineGridScale(min, max, precision.PointThreshold,
                out var scaleToInteger, out _, out double deduplicationTolerance)
            && TryFastTriangles(min, scaleToInteger, deduplicationTolerance, points2d,
                surfaceContour, point3dto2dMapping, point2dto3dMapping, out triangles, out degenerateContour);
    }

    /// <summary>
    /// Kern von <see cref="GetTriangles"/> (gleiches Muster wie <see cref="TryFastPath"/>):
    /// baut die Kontur array-basiert auf (<see cref="Triangulation.TryCreate"/> +
    /// <see cref="Triangulation.TryConstrainSegmentSnapped"/>) und liest die inneren Dreiecke direkt
    /// aus (<see cref="Triangulation.TryGetInteriorTriangles"/>). Liefert <c>false</c>, wenn ein
    /// Aufbau-Schritt scheitert, das Snap-Rounding neue Vertices erzeugt hat (für die existiert
    /// kein globaler 3D-Punktindex, und <see cref="GetTriangles"/> darf anders als
    /// <see cref="TryCreatePolygonPatch"/> keine neuen Punkte anlegen) oder die inneren Dreiecke
    /// nicht genau eine Komponente bilden.
    /// </summary>
    private static bool TryFastTriangles(
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        double deduplicationTolerance,
        ReadOnlySpan<Vector128<double>> points2d,
        SurfaceContour surfaceContour,
        ReadOnlySpan<int> point3dto2dMapping,
        ReadOnlySpan<int> point2dto3dMapping,
        out int[] triangles,
        out bool degenerateContour)
    {
        triangles = [];
        degenerateContour = false;

        if (!Triangulation.DeduplicateAndSortFirstFace(points2d, min, scaleToInteger, deduplicationTolerance,
                out var uniqueGridPoints, out var mapping))
        {
#if DEBUG
            ExportFastPathDiagnostics.DedupFail++;
#endif
            return false;
        }

        if (!Triangulation.TryCreate(uniqueGridPoints, out var triangulation) || triangulation is null)
        {
#if DEBUG
            ExportFastPathDiagnostics.CreateFail++;
#endif
            return false;
        }

        foreach (var edge in surfaceContour.Edges)
        {
            if (!triangulation.TryConstrainSegmentSnapped(
                    mapping[point3dto2dMapping[edge.Source]],
                    mapping[point3dto2dMapping[edge.Target]]))
            {
#if DEBUG
                ExportFastPathDiagnostics.ConstrainFail++;
#endif
                return false;
            }
        }

        if (triangulation.Points.Length != uniqueGridPoints.Length)
        {
#if DEBUG
            ExportFastPathDiagnostics.NewVertexFail++;
#endif
            return false;
        }

        if (!triangulation.TryGetInteriorTriangles(out triangles, out degenerateContour))
        {
#if DEBUG
            ExportFastPathDiagnostics.InteriorFail++;
            if (degenerateContour) ExportFastPathDiagnostics.DegenerateContour++;
#endif
            return false;
        }

        // Grid-Vertexindex -> globaler 3D-Punktindex; rückwärts befüllt, damit bei im Raster
        // zusammengefallenen Eingabepunkten der kleinste Eingabeindex gewinnt (wie im
        // Partition-Pfad von GetTriangles).
        var vertexMap = new int[uniqueGridPoints.Length];
        for (int i = mapping.Length - 1; i >= 0; i--)
        {
            vertexMap[mapping[i]] = point2dto3dMapping[i];
        }

        for (int i = 0; i < triangles.Length; i++)
        {
            triangles[i] = vertexMap[triangles[i]];
        }
#if DEBUG
        ExportFastPathDiagnostics.Success++;
#endif
        return true;
    }

#if DEBUG
    /// <summary>Temporäre Batch-Diagnose: an welchem Schritt TryFastTriangles scheitert.</summary>
    public static class ExportFastPathDiagnostics
    {
        public static int Success;
        public static int DedupFail;
        public static int CreateFail;
        public static int ConstrainFail;
        public static int NewVertexFail;
        public static int InteriorFail;
        public static int DegenerateContour;

        public static void PrintSummary()
        {
            Console.WriteLine("=== SurfaceCheck.TryFastTriangles (GetTriangles) Diagnostics ===");
            Console.WriteLine($"  Erfolg: {Success}");
            Console.WriteLine($"  Fehlschlag bei Dedup: {DedupFail}");
            Console.WriteLine($"  Fehlschlag bei Triangulation.TryCreate: {CreateFail}");
            Console.WriteLine($"  Fehlschlag bei TryConstrainSegmentSnapped: {ConstrainFail}");
            Console.WriteLine($"  Fehlschlag wegen neuer Snap-Rounding-Vertices: {NewVertexFail}");
            Console.WriteLine($"  Fehlschlag bei TryGetInteriorTriangles: {InteriorFail}");
            Console.WriteLine($"  davon degenerierte Kontur (leer exportiert statt Part-Abbruch): {DegenerateContour}");
        }
    }
#endif

    /// <summary>
    /// Design Break „Triangulations-Endspiel", Schritt T2: baut eine frische, LIVE
    /// <see cref="Triangulation"/> aus der VEREINIGUNG von <paramref name="contourPointIndices"/>/
    /// <paramref name="contourEdges"/> (aktuelle Kontur einer bestehenden Surface) und
    /// <paramref name="ring"/> (ein per <c>BuildingPartSolid.FindHolesAndOrientSurfaces</c>
    /// extrahierter, noch nicht zugeordneter Randring) auf derselben Surface-Ebene. Anders als
    /// <see cref="TryCreatePolygonPatch"/>/<see cref="TryMergePolygonEdges"/> wird hier NICHT
    /// nachträglich in eine bereits constrainte Triangulation eingefügt (das wäre laut
    /// <see cref="Triangulation.TryConstrainSegmentSnapped"/>s Bowyer-Watson-Vorbedingung unsicher —
    /// die Kavitätsflutung in <c>Triangulation.InsertPoint</c> prüft keine <c>IsFixedEdge</c>-Bits und
    /// könnte über eine bereits fixierte Kontur-Kante hinweg fluten): stattdessen wird zuerst die
    /// GESAMTE Punktmenge unconstrained aufgebaut und ERST DANACH werden alle Kontur- UND alle
    /// Ring-Kanten gemeinsam constraint — exakt das etablierte, sichere <see cref="TryFastPath"/>-
    /// Muster, nur mit erweitertem Eingabe-Punktesatz. Da Kontur und Ring denselben globalen
    /// Punktindex-Raum teilen (keine unabhängigen Digitalisierungen wie bei der ursprünglichen
    /// Reparatur), genügt zur Deduplizierung ein einfacher <c>Dictionary&lt;int,int&gt;</c> nach
    /// globalem Index — keine Geometrie-Toleranzsuche wie in <see cref="MapVertexIndicesToGlobal"/>.
    /// </summary>
    /// <param name="ring">
    /// Randring in Umlaufreihenfolge, wie ihn <c>RingFinder.TryExtractSafeRings</c> liefert; die
    /// Kanten werden wie in der produktiven Ring-Zuordnungsschleife rekonstruiert (letzter Eintrag
    /// verbindet sich zum ersten).
    /// </param>
    /// <param name="vertexToGlobal">
    /// Lokaler Triangulation-Vertexindex → globaler 3D-Punktindex, NUR für Vertices aus der
    /// Eingabemenge (Kontur ∪ Ring) gültig — ein während <see cref="Triangulation.TryConstrainSegmentSnapped"/>
    /// durch echten Kantenschnitt neu entstandener Snap-Rounding-Vertex hat keinen Eintrag (Wert
    /// bleibt <c>-1</c>): das ist im Erfolgsfall (Ring schließt sauber an die Kontur an) nicht zu
    /// erwarten und wird vom Aufrufer als Abweichung gewertet, nicht aufgelöst.
    /// </param>
    internal static bool TryBuildTriangulationFromContourAndRing(
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> allPoints3d,
        BitSet contourPointIndices,
        HashSet<OrientedEdge> contourEdges,
        List<(int Vertex, int SurfaceIndex)> ring,
        out Triangulation? triangulation,
        out Vector128<double> min,
        out Vector128<double> scaleToDouble,
        out int[] vertexToGlobal,
        out bool contourReinsertionCreatedNewVertex,
        out bool localDedupMergedDistinctGlobalPoints)
    {
        // Design Break „Triangulations-Endspiel" T5a: Ring in eine ungerichtete Kantenmenge (natürliche
        // Laufrichtung, wie der bisherige zyklische Walk sie ergab) übersetzen und an den
        // generalisierten Kern delegieren, der KEINE geschlossene Ringstruktur mehr voraussetzt.
        var ringEdges = new HashSet<OrientedEdge>(ring.Count);
        int walkSrc = ring[^1].Vertex;
        foreach (var (walkTgt, _) in ring)
        {
            ringEdges.Add(new OrientedEdge(walkSrc, walkTgt));
            walkSrc = walkTgt;
        }
        return TryBuildTriangulationFromContourAndEdges(precision, surfacePlane, allPoints3d,
            contourPointIndices, contourEdges, ringEdges,
            out triangulation, out min, out scaleToDouble, out vertexToGlobal,
            out contourReinsertionCreatedNewVertex, out localDedupMergedDistinctGlobalPoints);
    }

    /// <summary>
    /// Design Break „Triangulations-Endspiel", Schritt T5a: generalisierter Kern von
    /// <see cref="TryBuildTriangulationFromContourAndRing"/> — baut eine frische, LIVE
    /// <see cref="Triangulation"/> aus der VEREINIGUNG von <paramref name="contourPointIndices"/>/
    /// <paramref name="contourEdges"/> und einer UNGEORDNETEN Menge <paramref name="candidateEdges"/>
    /// (z. B. per Pro-Kante-Zuordnung einer Fläche zugewiesene offene Randkanten, ohne dass sie
    /// bereits einen geschlossenen Ring bilden müssen — anders als beim Ring-Fall gibt es hier keine
    /// zyklische Struktur vorauszusetzen). Gleicher Kern-Mechanismus wie
    /// <see cref="TryBuildTriangulationFromContourAndRing"/> (unconstrained aufbauen, dann ALLE
    /// Kontur- UND Kandidaten-Kanten gemeinsam constrainen, Überlappungs-Skip + Dedup-Toleranz-0
    /// unverändert), nur ohne den Ring-Walk-Schritt.
    /// </summary>
    internal static bool TryBuildTriangulationFromContourAndEdges(
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> allPoints3d,
        BitSet contourPointIndices,
        HashSet<OrientedEdge> contourEdges,
        HashSet<OrientedEdge> candidateEdges,
        out Triangulation? triangulation,
        out Vector128<double> min,
        out Vector128<double> scaleToDouble,
        out int[] vertexToGlobal,
        out bool contourReinsertionCreatedNewVertex,
        out bool localDedupMergedDistinctGlobalPoints)
    {
        triangulation = null;
        min = Vector128<double>.Zero;
        scaleToDouble = Vector128<double>.Zero;
        vertexToGlobal = [];
        contourReinsertionCreatedNewVertex = false;
        localDedupMergedDistinctGlobalPoints = false;

        var globalToArrayIndex = new Dictionary<int, int>();
        var points2d = new List<Vector128<double>>();
        var arrayIndexToGlobal = new List<int>();
        var localMin = Vector128.Create(double.MaxValue);
        var localMax = Vector128.Create(double.MinValue);

        // Lokale Funktion nimmt allPoints3d (ReadOnlySpan, ref-ähnlicher Typ) explizit als Parameter
        // entgegen -- ref-ähnliche Typen aus dem umschließenden Scope dürfen lokale Funktionen sonst
        // nicht implizit "einfangen" (CS9108).
        void AddIfNew(int globalIndex, ReadOnlySpan<Vector256<double>> points3d)
        {
            if (globalToArrayIndex.ContainsKey(globalIndex)) return;
            var p2d = surfacePlane.ProjectToLocal(points3d[globalIndex]);
            globalToArrayIndex[globalIndex] = points2d.Count;
            arrayIndexToGlobal.Add(globalIndex);
            points2d.Add(p2d);
            localMin = Vector128.Min(localMin, p2d);
            localMax = Vector128.Max(localMax, p2d);
        }

        foreach (int gi in contourPointIndices)
        {
            AddIfNew(gi, allPoints3d);
        }
        foreach (var edge in candidateEdges)
        {
            AddIfNew(edge.Source, allPoints3d);
            AddIfNew(edge.Target, allPoints3d);
        }

        if (points2d.Count < 3)
            return false;

        if (!Triangulation.TryDetermineGridScale(localMin, localMax, precision.PointThreshold,
                out var scaleToInteger, out scaleToDouble, out double _))
        {
#if DEBUG
            EndgameRingDiagnostics.GridScaleFail++;
#endif
            return false;
        }
        min = localMin;

        // BEWUSST deduplicationTolerance=0 statt des von TryDetermineGridScale gelieferten Werts:
        // anders als bei der ursprünglichen Reparatur (dort sind Rohpunkte tatsächlich noch nicht
        // dedupliziert) ist hier JEDER Eingabepunkt bereits ein eindeutiger globaler Index -- die
        // globale 3D-Dedup (Deduplication.Deduplicate3d) hat sie bewusst getrennt gehalten. Eine
        // zusätzliche toleranzbasierte LOKALE Verschmelzung (hier: zweier Punkte aus Kontur und Ring,
        // die auf DIESER Ebene projiziert zufällig nah beieinanderliegen) widerspricht dieser globalen
        // Entscheidung und verliert einen der beiden Vertices komplett -- root-caused an konkreten
        // DDn-Einzelfällen (Vertex 10/11, ~5,2 cm Abstand, unterhalb PointThreshold): 99,9 % aller
        // Abweichungen in EndgameRingDiagnostics korrelierten mit genau diesem Merge. Toleranz 0 lässt
        // nur noch echte, exakte Gitter-Kollisionen (identischer Rasterzelle) verschmelzen -- das bleibt
        // nötig, um entartete Dreiecke zu vermeiden.
        if (!Triangulation.DeduplicateAndSortFirstFace(CollectionsMarshal.AsSpan(points2d), min, scaleToInteger,
                0.0, out var uniqueGridPoints, out var mapping))
        {
#if DEBUG
            EndgameRingDiagnostics.DedupFail++;
#endif
            return false;
        }

#if DEBUG
        // Hypothese: DeduplicateAndSortFirstFace mergt hier LOKAL/geometrisch (Toleranz-basiert) zwei
        // Punkte, die als globale Indizes bewusst unterschiedlich sind (die globale Dedup,
        // Deduplication.Deduplicate3d, hat sie schon einmal geprüft und getrennt gelassen). Das kann
        // passieren, weil hier Punkte aus MEHREREN ursprünglichen Surfaces (Kontur ∪ Ring) gemeinsam neu
        // projiziert/quantisiert werden -- ein Kollisionsfall, den die produktive XOR-Toggle-Logik
        // (arbeitet nur auf exakten globalen Indizes, nie auf Geometrie) gar nicht kennt.
        if (uniqueGridPoints.Length < points2d.Count)
        {
            EndgameRingDiagnostics.LocalDedupMergedDistinctGlobalPoints++;
            localDedupMergedDistinctGlobalPoints = true;
        }
#endif

        if (!Triangulation.TryCreate(uniqueGridPoints, out var t) || t is null)
        {
#if DEBUG
            EndgameRingDiagnostics.CreateFail++;
#endif
            return false;
        }

        bool TryConstrainGlobal(int srcGlobal, int tgtGlobal)
        {
            int srcLocal = mapping[globalToArrayIndex[srcGlobal]];
            int tgtLocal = mapping[globalToArrayIndex[tgtGlobal]];
            return t.TryConstrainSegmentSnapped(srcLocal, tgtLocal);
        }

        // Ring-Kanten, die EXAKT (gleiche Richtung) mit einer bestehenden Kontur-Kante zusammenfallen,
        // entsprechen dem produktiven contourEdges.Remove(edge)-Zweig (BuildingPartSolid.Orientation.cs)
        // -- die Kante wird dort komplett entfernt/interior, NICHT ersetzt. Beide Seiten müssen das
        // spiegeln: die Kontur-Kante darf nicht fixiert werden (sonst bleibt sie fälschlich Randkante)
        // UND die geflippte Ring-Kante darf nicht zusätzlich fixiert werden (sonst entsteht eine in
        // beiden Richtungen fixierte Kante, die die Winding-Number-Klassifizierung benachbarter
        // Dreiecke verfälscht -- root-caused an konkreten DDn-Einzelfällen, siehe Commit-Historie).
        // candidateEdges liegt bereits als ungerichtete "natürliche Richtung"-Kantenmenge vor (beim
        // Ring-Aufruf per Walk erzeugt, beim Pro-Kante-Zuordnungsfall direkt aus dem BoundaryGraph) --
        // kein erneuter Walk nötig, anders als beim ursprünglichen Ring-spezifischen Code.
        var ringEdgesUnflipped = candidateEdges;

#if DEBUG
        // Diagnose-Hypothese: die eigene Kontur (bereits eine gültige, constrainte Randkurve) wird
        // hier unter einer NEU berechneten Grid-Skala requantisiert -- ein Punkt, der in der
        // ORIGINAL-Triangulation exakt kollinear zu zwei Nachbarn war (z. B. ein per
        // TrySnapInsertOnEdge gesplitteter Kontur-Vertex), muss das unter der neuen Skala/dem neuen
        // Anker NICHT mehr exakt sein -- dann greift GetTransversalsAndConstrainCollinears
        // "folge bereits kollinearen Kanten"-Fastpath nicht mehr und es entsteht unerwartet ein NEUER
        // Snap-Rounding-Vertex, obwohl reine Kontur-Wiedereinfügung (derselbe Punktesatz) das
        // eigentlich nie bräuchte. VertexCount-Wachstum während dieser Schleife ist der direkte
        // Nachweis.
        int vertexCountBeforeContour = t.VertexCount;
#endif
        foreach (var edge in contourEdges)
        {
            if (ringEdgesUnflipped.Contains(edge))
                continue; // per Ring "entfernt" -- nicht fixieren (produktives Remove-Pendant)
            if (!TryConstrainGlobal(edge.Source, edge.Target))
            {
#if DEBUG
                EndgameRingDiagnostics.ConstrainFail++;
#endif
                return false;
            }
        }
#if DEBUG
        if (t.VertexCount > vertexCountBeforeContour)
        {
            EndgameRingDiagnostics.ContourReinsertionCreatedNewVertex++;
            contourReinsertionCreatedNewVertex = true;
        }
#endif

        // Richtung GEFLIPPT (tgt->src statt src->tgt) einfügen: das Fixed-Bit einer Kante ist
        // richtungsabhängig (nur eine der beiden Richtungen trägt es, siehe
        // Triangulation.MarkFixed/SplitFixedEdgeAt) und bestimmt in ClassifyFaces das Vorzeichen der
        // Winding-Number-Änderung beim Queren -- exakt das Pendant zur produktiven Toggle-Logik in
        // FindHolesAndOrientSurfaces, die einen neuen Lochrand ebenfalls über edge.Flipped einträgt
        // (contourEdges.Add(edge.Flipped)), nicht in der rohen Ring-Laufrichtung.
        foreach (var edge in candidateEdges)
        {
            if (contourEdges.Contains(edge))
                continue; // "entfernt" statt ersetzt -- siehe Kommentar oben
            if (!TryConstrainGlobal(edge.Target, edge.Source))
            {
#if DEBUG
                EndgameRingDiagnostics.ConstrainFail++;
#endif
                return false;
            }
        }

        vertexToGlobal = new int[t.VertexCount];
        Array.Fill(vertexToGlobal, -1);
        for (int i = 0; i < mapping.Length; i++)
        {
            vertexToGlobal[mapping[i]] = arrayIndexToGlobal[i];
        }

        triangulation = t;
        return true;
    }

#if DEBUG
    /// <summary>
    /// Batch-Diagnose für <see cref="TryBuildTriangulationFromContourAndRing"/> (Design Break
    /// „Triangulations-Endspiel", seit Schritt T3 der produktive Ring-Zuordnungspfad in
    /// <c>BuildingPartSolid.FindHolesAndOrientSurfaces</c>, mit XOR-Toggle als Fallback bei jedem
    /// Fehlschlag hier).
    /// </summary>
    public static class EndgameRingDiagnostics
    {
        public static int GridScaleFail;
        public static int DedupFail;
        public static int CreateFail;
        public static int ConstrainFail;
        public static int ContourFail;
        public static int ContourReinsertionCreatedNewVertex;
        public static int LocalDedupMergedDistinctGlobalPoints;

        public static void PrintSummary()
        {
            Console.WriteLine("=== SurfaceCheck.TryBuildTriangulationFromContourAndRing Diagnostics (T3) ===");
            Console.WriteLine($"  Grid-Skala gesprengt: {GridScaleFail}");
            Console.WriteLine($"  Fehlschlag bei Dedup: {DedupFail}");
            Console.WriteLine($"  Fehlschlag bei Triangulation.TryCreate: {CreateFail}");
            Console.WriteLine($"  Fehlschlag bei TryConstrainSegmentSnapped (Kontur oder Ring): {ConstrainFail}");
            Console.WriteLine($"  Fehlschlag bei TryGetBoundaryContour: {ContourFail}");
            Console.WriteLine($"  Re-Quantisierung erzeugt unerwarteten neuen Vertex schon bei reiner Kontur-Wiedereinfügung: {ContourReinsertionCreatedNewVertex}");
            Console.WriteLine($"  Lokale Dedup mergt zwei unterschiedliche globale Punkte: {LocalDedupMergedDistinctGlobalPoints}");
        }
    }
#endif

} // class

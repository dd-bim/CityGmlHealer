using CityGMLBuildingPartHealer.Topology2D.Core;
using CityGMLBuildingPartHealer.Topology2D.Indexed;

using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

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
    internal static bool GetTriangles(
        string surfaceId,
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

} // class

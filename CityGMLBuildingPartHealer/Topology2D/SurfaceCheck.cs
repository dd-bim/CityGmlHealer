using CityGMLBuildingPartHealer.Topology2D.Core;
using CityGMLBuildingPartHealer.Topology2D.Indexed;

using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;


/// <summary>
/// Bindeglied zwischen den 2D-projizierten Rohpunkten einer Surface und der
/// Halbkanten-Topologie in <see cref="Partition"/>: baut die constrained Delaunay-Triangulation
/// auf, klassifiziert Faces per Winding-Number (löst so auch Löcher/Selbstüberschneidungen der
/// Eingabepolygone auf) und liefert die bereinigte Randkontur bzw. die finale Triangulierung zurück.
/// </summary>
public static class SurfaceCheck
{
    /// <summary>
    /// Baut aus den Eingabe-Randkanten eine bereinigte Polygon-Contour auf (Triangulation +
    /// Constraint-Einfügung + Winding-Number-Klassifizierung + Kollinear-Bereinigung, siehe
    /// <see cref="TryInner"/>).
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
            out double deduplicationTolerance))
        {
            surfaceErrors = SurfaceError.InvalidTopology;
            goto Failure;
        }

        // Schneller Vorpfad (array-basierte Triangulation, siehe Indexed/Triangulation*.cs): deckt
        // den schnittfreien Normalfall ab. Scheitert er irgendwo (echter Kantenschnitt nötig,
        // kollineare Randpunkte, mehrdeutige Komponenten), bleibt der bestehende, unveränderte
        // Partition-Pfad unten der alleinige Fallback — kein Versuch, einen Teilzustand zu retten.
        if (TryFastPath(precision, surfacePlane, allPoints3d, min, scaleToInteger, scaleToDouble,
                deduplicationTolerance, inputPoints, inputBoundaryEdges, doUnion: false,
                out newPoints, out outputBoundary))
        {
            surfaceErrors = SurfaceError.None;
            return true;
        }

        if (!TryInner(surfaceId, 5, false, precision, scaleToInteger, scaleToDouble, deduplicationTolerance,
         min, max, inputPoints, inputBoundaryEdges, out var subVertices,
         out OrientedEdge[] boundaryEdges, out var usedSubVertices, out surfaceErrors, out double area))
        {
            goto Failure;
        }

        MapSubVerticesToGlobal(precision, surfacePlane, allPoints3d,
            subVertices, usedSubVertices, boundaryEdges,
            out newPoints, out var contourPointIndices, out var contourEdges);

        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges, area);

        return true;
    Failure:
        newPoints = [];
        outputBoundary = null;
        return false;
    }

    /// <summary>
    /// Schneller Vorpfad zu <see cref="TryInner"/>: baut die unconstrained Delaunay-Triangulation
    /// der Eingabepunkte array-basiert auf (<see cref="Triangulation.TryCreate"/>), fügt alle
    /// Randkanten ein (<see cref="Triangulation.TryConstrainSegmentSnapped"/> — primär flip-basiert,
    /// bei einem echten Kantenschnitt mit bereits fixierten Kanten per Snap-Rounding: Schnittpunkt
    /// aufs Integer-Gitter runden und als echten Vertex einfügen, statt wie der DCEL-Fallback
    /// exakte <see cref="Fraction"/>-Zwischenpunkte zu halten) und liest bei Erfolg die Randkontur
    /// direkt aus den Arrays (<see cref="Triangulation.TryGetBoundaryContour"/>). Bricht irgendein
    /// Schritt ab — ein Guard im Snap-Rounding trippt, der Ringexport findet kollineare Randpunkte
    /// oder keine eindeutige Komponente — liefert diese Methode <c>false</c>, ohne einen
    /// Teilzustand zurückzugeben; der Aufrufer verwirft ihn vollständig und fällt auf den
    /// bestehenden <see cref="Partition"/>-Pfad (<see cref="TryInner"/>) zurück. Für den Union-Fall
    /// (<see cref="TryMergePolygonEdges"/>) reicht <paramref name="doUnion"/> die dort strengere
    /// Eindeutigkeits-Prüfung (keine gemischten Winding-Number-Vorzeichen, siehe
    /// <see cref="Partition.GetPolygonFaces"/> mit <c>doUnion=true</c>) an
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
        out SurfaceContour? outputBoundary)
    {
        newPoints = [];
        outputBoundary = null;
#if DEBUG
        var diagnostics = doUnion ? FastPathDiagnostics.Union : FastPathDiagnostics.Patch;
#endif

        if (!Partition.DeduplicateAndSortFirstFace(inputPoints, min, scaleToInteger, deduplicationTolerance,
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
            usedVertices, boundaryEdges, out newPoints, out var contourPointIndices, out var contourEdges);

        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges, area);
#if DEBUG
        diagnostics.Success++;
#endif
        return true;
    }

#if DEBUG
    /// <summary>
    /// Temporäre Batch-Diagnose: an welcher Stelle TryFastPath auf Partition zurückfällt —
    /// getrennt für den Patch-Fall (<see cref="TryCreatePolygonPatch"/>) und den Union-Fall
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
            Console.WriteLine($"  Fallback bei Dedup: {DedupFail}");
            Console.WriteLine($"  Fallback bei Triangulation.TryCreate (initialer unconstrained Aufbau): {CreateFail}");
            Console.WriteLine($"  Fallback bei TryConstrainSegmentSnapped: {ConstrainFail}");
            Console.WriteLine($"  Fallback bei TryGetBoundaryContour: {ContourFail}");
        }
    }
#endif

    /// <summary>
    /// Array-Variante von <see cref="MapSubVerticesToGlobal"/>: bildet Vertexindizes der
    /// Index-<see cref="Triangulation"/> (statt <see cref="SubVertex"/>) auf globale Punktindizes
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
        out HashSet<OrientedEdge> contourEdges)
    {
        var vertexMap = new int[gridPoints.Length];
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
    }

    /// <summary>
    /// Bildet die verwendeten SubVertices der 2D-Partition auf globale Punktindizes ab.
    /// Ziel: die Originalkoordinaten weitestgehend behalten — jeder SubVertex rastet
    /// auf den nächstliegenden vorhandenen Punkt innerhalb der Punkttoleranz ein;
    /// nur wirklich neue Positionen (z. B. Schnittpunkte) werden als neue Punkte
    /// (Indizes ab <c>allPoints3d.Length</c>) zurückgegeben.
    /// </summary>
    private static void MapSubVerticesToGlobal(
        in Precision precision,
        IPlane surfacePlane,
        ReadOnlySpan<Vector256<double>> allPoints3d,
        ReadOnlySpan<SubVertex> subVertices,
        BitSet usedSubVertices,
        ReadOnlySpan<OrientedEdge> boundaryEdges,
        out Vector256<double>[] newPoints,
        out BitSet contourPointIndices,
        out HashSet<OrientedEdge> contourEdges)
    {
        var vertexMap = new int[subVertices.Length];
        var newPointsList = new List<Vector256<double>>();
        contourPointIndices = new BitSet();
        // Bereits vergebene globale Indizes: verhindert, dass zwei SubVertices auf
        // denselben Punkt einrasten und dabei Kanten degenerieren würden
        var claimed = new BitSet(allPoints3d.Length);
        int offset = allPoints3d.Length;
        double thresholdSq = precision.PointThresholdSquared;

        foreach (int svi in usedSubVertices)
        {
            var point3d = surfacePlane.ProjectToGlobal(subVertices[svi].Point);

            // Nächstliegenden vorhandenen Punkt innerhalb der Toleranz suchen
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

            vertexMap[svi] = pointIndex;
            contourPointIndices.Add(pointIndex);
        }

        contourEdges = new HashSet<OrientedEdge>(boundaryEdges.Length);
        foreach (var edge in boundaryEdges)
        {
            contourEdges.Add(new OrientedEdge(vertexMap[edge.Source], vertexMap[edge.Target]));
        }

        newPoints = [.. newPointsList];
    }

    /// <summary>
    /// Baut die vereinigte Contour zweier bereits gemergter (koplanarer) Surfaces neu über die
    /// Topologie-Pipeline auf (<see cref="TryInner"/> mit <c>dounion=true</c>), damit die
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

        if (!Partition.TryDetermineGridScale(min, max, precision.PointThreshold,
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

        // Schneller Vorpfad wie in TryCreatePolygonPatch, mit der strengeren Union-Prüfung
        // (doUnion=true: keine gemischten Winding-Number-Vorzeichen); bei jedem Scheitern bleibt
        // der bestehende Partition-Pfad (TryInner mit dounion=true) unverändert der Fallback.
        if (TryFastPath(precision, surfacePlane, inputPoints3d, min, scaleToInteger, scaleToDouble,
                deduplicationTolerance, points2d, edges, doUnion: true,
                out newPoints, out outputBoundary))
        {
            return true;
        }

        if (!TryInner(surfaceId, 5, true, precision, scaleToInteger, scaleToDouble, deduplicationTolerance,
             min, max, points2d, edges, out var subVertices,
             out OrientedEdge[] boundaryEdges, out var usedSubVertices,
             out _, out double area))
        {
            goto Failure;
        }

        MapSubVerticesToGlobal(precision, surfacePlane, inputPoints3d,
            subVertices, usedSubVertices, boundaryEdges,
            out newPoints, out var contourPointIndices, out var contourEdges);

        outputBoundary = new SurfaceContour(contourPointIndices, contourEdges, area);

        return true;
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

        // Schneller Vorpfad (array-basierte Triangulation), gleiches Muster wie TryFastPath in
        // TryCreatePolygonPatch: deckt den schnittfreien Normalfall ab, fällt bei jeder
        // Abweichung (Snap-Rounding-Vertex nötig, mehrdeutige Komponenten) auf den bestehenden,
        // unveränderten Partition-Pfad unten zurück.
        if (Partition.TryDetermineGridScale(min, max, precision.PointThreshold,
                out var scaleToInteger, out _, out double fastDeduplicationTolerance)
            && TryFastTriangles(min, scaleToInteger, fastDeduplicationTolerance, points2d,
                surfaceContour, point3dto2dMapping, point2dto3dMapping, out triangles))
        {
            return true;
        }

        if (!Partition.TryCreate(precision, points2d,min, max,
            out double deduplicationTolerance, out var partition, out var mapping) || partition is null)
        {
            goto Failure;
        }

        var inputSubVertices = new SubVertex[points2d.Length];
        var vertexMap = new int[partition.Vertices.Count];
        //var partition = new Partition(inputPoints.Length, min, max);
        for (int i = mapping.Length - 1; i >= 0; i--)
        {
            vertexMap[mapping[i]] = point2dto3dMapping[i];
        }

        foreach (var edge in surfaceContour.Edges)
        {
            if (!partition.TryConstraintSegment(
                partition.Vertices[mapping[point3dto2dMapping[edge.Source]]],
                partition.Vertices[mapping[point3dto2dMapping[edge.Target]]]))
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

    /// <summary>
    /// Schneller Vorpfad zu <see cref="GetTriangles"/> (gleiches Muster wie <see cref="TryFastPath"/>):
    /// baut die Kontur array-basiert auf (<see cref="Triangulation.TryCreate"/> +
    /// <see cref="Triangulation.TryConstrainSegmentSnapped"/>) und liest die inneren Dreiecke direkt
    /// aus (<see cref="Triangulation.TryGetInteriorTriangles"/>). Liefert <c>false</c> für den
    /// Fallback auf den <see cref="Partition"/>-Pfad, wenn ein Aufbau-Schritt scheitert, das
    /// Snap-Rounding neue Vertices erzeugt hat (für die existiert kein globaler 3D-Punktindex, und
    /// <see cref="GetTriangles"/> darf anders als <see cref="TryCreatePolygonPatch"/> keine neuen
    /// Punkte anlegen) oder die inneren Dreiecke nicht genau eine Komponente bilden.
    /// </summary>
    private static bool TryFastTriangles(
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        double deduplicationTolerance,
        ReadOnlySpan<Vector128<double>> points2d,
        SurfaceContour surfaceContour,
        ReadOnlySpan<int> point3dto2dMapping,
        ReadOnlySpan<int> point2dto3dMapping,
        out int[] triangles)
    {
        triangles = [];

        if (!Partition.DeduplicateAndSortFirstFace(points2d, min, scaleToInteger, deduplicationTolerance,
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

        if (!triangulation.TryGetInteriorTriangles(out triangles))
        {
#if DEBUG
            ExportFastPathDiagnostics.InteriorFail++;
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
    /// <summary>Temporäre Batch-Diagnose: an welcher Stelle TryFastTriangles auf Partition zurückfällt.</summary>
    public static class ExportFastPathDiagnostics
    {
        public static int Success;
        public static int DedupFail;
        public static int CreateFail;
        public static int ConstrainFail;
        public static int NewVertexFail;
        public static int InteriorFail;

        public static void PrintSummary()
        {
            Console.WriteLine("=== SurfaceCheck.TryFastTriangles (GetTriangles) Diagnostics ===");
            Console.WriteLine($"  Erfolg: {Success}");
            Console.WriteLine($"  Fallback bei Dedup: {DedupFail}");
            Console.WriteLine($"  Fallback bei Triangulation.TryCreate: {CreateFail}");
            Console.WriteLine($"  Fallback bei TryConstrainSegmentSnapped: {ConstrainFail}");
            Console.WriteLine($"  Fallback wegen neuer Snap-Rounding-Vertices: {NewVertexFail}");
            Console.WriteLine($"  Fallback bei TryGetInteriorTriangles: {InteriorFail}");
        }
    }
#endif

    /// <summary>
    /// Kernlogik: baut die Delaunay-Triangulation der Eingabepunkte auf, fügt die Randkanten als
    /// Constraints ein, klassifiziert die Faces per Winding-Number und liest daraus die finale
    /// Randkontur aus (<see cref="Partition.GetComponentRings"/>). Entfernt
    /// <see cref="Partition.GetComponentRings"/> dabei kollineare Punkte oder entstehen neue
    /// Vertices (Constraint-Schnittpunkte), ändern sich Adjazenzen/Indizes grundlegend — in diesem
    /// Fall wird die komplette Triangulation mit den bereinigten Punkten neu aufgebaut
    /// (rekursiver Aufruf mit <paramref name="count"/>-1, max. 5 Versuche über den äußeren
    /// Aufrufer), bis ein stabiler Zustand erreicht ist oder das Kontingent aufgebraucht ist.
    /// </summary>
    private static bool TryInner(
        string surfaceId,
         int count, bool dounion,
         in Precision precision,
         Vector128<double> scaleToInteger,
         Vector128<double> scaleToDouble,
         double deduplicationTolerance,
         Vector128<double> min,
         Vector128<double> max,
         ReadOnlySpan<Vector128<double>> inputPoints,
         ReadOnlySpan<OrientedEdge> inputBoundaryEdges,
         out SubVertex[] subVertices,
         out OrientedEdge[] boundaryEdges,
         out BitSet usedSubVertices,
         out SurfaceError surfaceErrors,
         out double area)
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

        if(!Partition.TryCreate(inputPoints, min, max, scaleToInteger, scaleToDouble, deduplicationTolerance,
            out var partition, out var mapping) || partition is null)
        {
            surfaceErrors = SurfaceError.InvalidTopology;
            goto Failure;
        }

        var constraintEdges = new List<OrientedEdge>();
        foreach (var edge in inputBoundaryEdges)
        {
            if (!partition.TryConstraintSegment(
                partition.Vertices[mapping[edge.Source]],
                partition.Vertices[mapping[edge.Target]]))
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
                partition.Vertices[mapping[edge.Source]],
                partition.Vertices[mapping[edge.Target]]))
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
        if (!partition.GetComponentRings(precision, boundarySubHalfEdges, 
            out usedSubVertices, out boundaryEdges, 
            out bool removedCollinear, out bool hasNewVertices,
            out area)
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
            return TryInner(surfaceId, --count, false, precision, scaleToInteger, scaleToDouble, deduplicationTolerance,
                min, max, newInputPoints, boundaryEdges, out subVertices, out boundaryEdges,
                out usedSubVertices, out surfaceErrors, out area);
        }
#if false
        var wn = partition.ClassifyFaces();
        partition.WriteSvg($"{surfaceId}_final", wn);
#endif
        subVertices = [.. partition.SubVertices];
        return true;
    Failure:
        subVertices = [];
        usedSubVertices = new BitSet();
        boundaryEdges = [];
        area = 0;
        return false;
    }

} // class

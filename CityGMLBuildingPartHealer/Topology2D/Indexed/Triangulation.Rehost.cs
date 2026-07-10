using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

public sealed partial class Triangulation
{
    /// <summary>
    /// Rekonstruiert eine voll benutzbare <see cref="Triangulation"/> aus einem rein kombinatorischen
    /// <see cref="TriangulationTopology"/>-Schnappschuss (Design Break „Triangulations-Endspiel",
    /// Schritt T1): die Dreiecks-/Twin-/Fixed-Edge-Struktur wird 1:1 übernommen (sie hängt nur von der
    /// relativen Punktordnung ab, nicht von konkreten Ganzzahlwerten — siehe
    /// <see cref="TriangulationTopology"/>), nur die Integer-Gitter-Koordinaten werden aus den
    /// AKTUELLEN globalen 3D-Punkten neu bestimmt (<paramref name="plane"/> re-projiziert,
    /// <see cref="TryDetermineGridScale"/> neu skaliert). Damit bleibt die Grid-Skala nicht an die
    /// ursprüngliche Bounding Box gebunden — wächst der Punktkreis (z. B. um Fremdpunkte einer
    /// Nachbarfläche), wird hier automatisch neu skaliert. Liefert <c>false</c>, wenn die neue
    /// Bounding Box das Integer-Raster sprengt (<see cref="TryDetermineGridScale"/>-Fehlschlag) oder
    /// ein <see cref="TriangulationTopology.VertexToGlobal"/>-Eintrag keinen gültigen globalen Punkt
    /// mehr referenziert (z. B. weil der Punkt inzwischen entfernt wurde) — beides dokumentierte,
    /// erwartete Fallback-Fälle, kein Korrektheitsrisiko für den Aufrufer.
    /// </summary>
    public static bool TryRehost(
        TriangulationTopology topo,
        IPlane plane,
        in Precision precision,
        ReadOnlySpan<Vector256<double>> globalPoints3d,
        out Triangulation? triangulation,
        out Vector128<double> min,
        out Vector128<double> scaleToDouble)
    {
        triangulation = null;
        int n = topo.VertexCount;
        var local2d = new Vector128<double>[n];
        min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        scaleToDouble = Vector128<double>.Zero;

        for (int i = 0; i < n; i++)
        {
            int gi = topo.VertexToGlobal[i];
            if (gi < 0 || gi >= globalPoints3d.Length)
            {
#if DEBUG
                RehostDiagnostics.InvalidGlobalIndex++;
#endif
                return false;
            }
            var p2d = plane.ProjectToLocal(globalPoints3d[gi]);
            local2d[i] = p2d;
            min = Vector128.Min(min, p2d);
            max = Vector128.Max(max, p2d);
        }

        if (!TryDetermineGridScale(min, max, precision.PointThreshold,
                out var scaleToInteger, out scaleToDouble, out _))
        {
#if DEBUG
            RehostDiagnostics.GridScaleFail++;
#endif
            return false;
        }

        var gridPoints = new Vector128<long>[n];
        for (int i = 0; i < n; i++)
        {
            gridPoints[i] = local2d[i].ToIntegerGrid(min, scaleToInteger);
        }

        triangulation = new Triangulation(topo, gridPoints);
#if DEBUG
        RehostDiagnostics.Success++;
#endif
        return true;
    }

    /// <summary>
    /// Baut die internen Arrays direkt aus einem <see cref="TriangulationTopology"/>-Schnappschuss auf
    /// (keine Bowyer-Watson-Einfügung, siehe <see cref="TryRehost"/>). <see cref="_vertexIncident"/>
    /// wird dabei aus den lebenden Dreiecken neu abgeleitet (irgendeine inzidente Halbkante pro Vertex
    /// genügt — <see cref="SkipGhost"/> löst an jeder Aufrufstelle selbst auf, falls die gewählte
    /// Kante zufällig auf den Ghost-Vertex zeigt), da dieses Feld bewusst nicht Teil des schlanken
    /// Zwischenformats ist.
    /// </summary>
    private Triangulation(TriangulationTopology topo, Vector128<long>[] gridPoints)
    {
        _points = new List<Vector128<long>>(gridPoints);
        _triVerts = new List<int>(topo.TriVerts);
        _triOpp = new List<int>(topo.TriOpp);
        _fixedEdges = topo.FixedEdges.Clone();
        _deletedTriangles = topo.DeletedTriangles.Clone();

        _freeTriangles = new Stack<int>();
        foreach (int t in _deletedTriangles)
        {
            _freeTriangles.Push(t);
        }

        _vertexIncident = new List<int>(new int[gridPoints.Length]);
        int triCount = topo.TriangleCount;
        _lastTriangle = 0;
        bool foundRealTriangle = false;
        for (int t = 0; t < triCount; t++)
        {
            if (_deletedTriangles.Contains(t)) continue;
            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int vertex = _triVerts[baseE + c];
                if (!IsGhost(vertex))
                {
                    _vertexIncident[vertex] = baseE + c;
                }
            }
            if (!foundRealTriangle && !IsGhostTriangle(t))
            {
                _lastTriangle = t;
                foundRealTriangle = true;
            }
        }
    }

#if DEBUG
    /// <summary>Temporäre Batch-Diagnose: wie oft/warum <see cref="TryRehost"/> scheitert.</summary>
    public static class RehostDiagnostics
    {
        public static int Success;
        public static int InvalidGlobalIndex;
        public static int GridScaleFail;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation.TryRehost Diagnostics ===");
            Console.WriteLine($"  Erfolg: {Success}");
            Console.WriteLine($"  Ungültiger globaler Punktindex: {InvalidGlobalIndex}");
            Console.WriteLine($"  Grid-Skala gesprengt (Fremd-BBox zu groß): {GridScaleFail}");
        }
    }
#endif
}

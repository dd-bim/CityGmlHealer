using CityGmlGeometry;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

/// <summary>
/// Schlanke, array-basierte Delaunay-Triangulation (historisch als schnelle Vorstufe zur inzwischen
/// vollständig entfernten DCEL-basierten <c>Partition</c>-Klasse entstanden, heute der einzige Pfad):
/// Dreiecke liegen als flache <c>int</c>-Arrays vor (<see cref="_triVerts"/>/<see cref="_triOpp"/>,
/// 3 Einträge pro Dreieck), gerichtete Halbkanten werden nicht als eigene Objekte gehalten, sondern
/// rein positionell als <c>edgeId = dreieck*3+ecke</c> adressiert. Der unbeschränkte Rand wird über
/// "Ghost-Dreiecke" modelliert (ein virtueller Vertex <see cref="GhostVertex"/> "im Unendlichen", ein
/// Ghost-Dreieck pro Hüllkante) — das macht Punktlokalisierung, Kavitäts-Wachstum und Neuvermaschung
/// in <c>Triangulation.Insert.cs</c> vollständig uniform (kein Sonderfall für Hüllerweiterung nötig).
/// Deckt Aufbau, echte Kantenschnitte per Snap-Rounding (<c>Triangulation.Constrain.cs</c>) und
/// Face-Klassifizierung/Ringexport (<c>Triangulation.Faces.cs</c>) vollständig ab; es gibt keinen
/// Fallback-Pfad mehr.
/// </summary>
public sealed partial class Triangulation
{
    private static readonly int[] NextCorner = [1, 2, 0];
    private static readonly int[] PrevCorner = [2, 0, 1];

    /// <summary>
    /// Sentinel für den virtuellen Ghost-Vertex — bewusst von der Vertex-Anzahl entkoppelt (anders
    /// als früher, wo er als letzter Array-Index geführt wurde), damit echte Vertices per
    /// <see cref="AppendVertex"/> beliebig nachträglich angehängt werden können, ohne den Ghost
    /// jemals umnummerieren zu müssen. Kein Eintrag in <see cref="_points"/> nötig: jeder Zugriffspfad
    /// prüft <see cref="IsGhost"/>/<see cref="IsGhostTriangle"/> vorher oder überspringt den
    /// Ghost-Vertex explizit über <see cref="SkipGhost"/>, <c>_points[GhostVertex]</c> wird nirgends
    /// dereferenziert.
    /// </summary>
    private const int GhostVertex = -1;

    private readonly List<int> _triVerts;
    private readonly List<int> _triOpp;
    private readonly Stack<int> _freeTriangles;
    private readonly BitSet _deletedTriangles;
    private readonly BitSet _fixedEdges;
    private readonly List<Vector128<long>> _points;
    private readonly List<int> _vertexIncident;
    private int _lastTriangle;

    /// <summary>Anzahl echter (Nicht-Ghost-)Vertices (inklusive nachträglich per <see cref="AppendVertex"/> eingefügter).</summary>
    public int VertexCount => _points.Count;

    /// <summary>Anzahl belegter Dreiecks-Slots (inklusive gelöschter, wiederverwendbarer Slots).</summary>
    public int TriangleCount => _triVerts.Count / 3;

    /// <summary>Ganzzahl-Rasterkoordinaten aller echten Vertices, indiziert 0..VertexCount-1.</summary>
    public ReadOnlySpan<Vector128<long>> Points => CollectionsMarshal.AsSpan(_points);

    /// <summary>
    /// Schnappschuss der rein kombinatorischen Struktur dieser fertig constrainten Triangulation
    /// (Design Break „Triangulations-Endspiel", Schritt T1), siehe <see cref="TriangulationTopology"/>.
    /// <paramref name="vertexToGlobal"/> (Länge <see cref="VertexCount"/>, lokaler Vertex-Index →
    /// globaler 3D-Punktindex) liefert der Aufrufer, der diese Abbildung ohnehin beim Zurückschreiben
    /// der Kontur in globale Indizes bildet (siehe <c>SurfaceCheck.MapVertexIndicesToGlobal</c>).
    /// </summary>
    public TriangulationTopology ExportTopology(ReadOnlySpan<int> vertexToGlobal)
    {
        if (vertexToGlobal.Length != VertexCount)
            throw new ArgumentException($"vertexToGlobal length ({vertexToGlobal.Length}) must match VertexCount ({VertexCount}).", nameof(vertexToGlobal));

        return new TriangulationTopology(
            [.. _triVerts],
            [.. _triOpp],
            _fixedEdges.Clone(),
            _deletedTriangles.Clone(),
            vertexToGlobal.ToArray());
    }

    private Triangulation(ReadOnlySpan<Vector128<long>> uniqueGridPoints)
    {
        int n = uniqueGridPoints.Length;
        int triCapacityGuess = Math.Max(8, (2 * n) + 4);
        _points = new List<Vector128<long>>(triCapacityGuess);
        _points.AddRange(uniqueGridPoints);

        _triVerts = new List<int>(triCapacityGuess * 3);
        _triOpp = new List<int>(triCapacityGuess * 3);
        _freeTriangles = new Stack<int>();
        _deletedTriangles = new BitSet();
        _fixedEdges = new BitSet();
        _vertexIncident = new List<int>(triCapacityGuess);
        _vertexIncident.AddRange(new int[n]);
        _lastTriangle = 0;
    }

    /// <summary>
    /// Hängt einen neuen echten Vertex an (z. B. ein auf das Gitter gerundeter Constraint-
    /// Schnittpunkt, siehe <see cref="TrySnapInsertOnEdge"/>) und liefert dessen neuen Index.
    /// <see cref="_vertexIncident"/> wird vorläufig auf <c>-1</c> gesetzt; der Aufrufer muss ihn
    /// nach dem eigentlichen Mesh-Umbau auf eine gültige inzidente Kante setzen.
    /// </summary>
    private int AppendVertex(Vector128<long> p)
    {
        int v = _points.Count;
        _points.Add(p);
        _vertexIncident.Add(-1);
        return v;
    }

    /// <summary>
    /// Baut die unconstrained Delaunay-Triangulation der bereits deduplizierten, CCW-sortierten
    /// Rasterpunkte auf (analog <c>Partition.TryCreate</c>,
    /// nur ohne den vorgelagerten Dedup-Schritt — der bleibt beim Aufrufer, siehe
    /// <c>Partition.DeduplicateAndSortFirstFace</c>). <paramref name="uniqueGridPoints"/> muss
    /// mindestens 3, garantiert nicht-kollineare, CCW-orientierte Punkte enthalten (Index 0,1,2 bilden
    /// das Startdreieck).
    /// </summary>
    /// <returns>
    /// <c>false</c>, wenn ein einzufügender Punkt exakt kollinear mit einer bestehenden Kante der
    /// Kavitäts-Randkette liegt (<see cref="InsertPoint"/>) — ein entartetes Dreieck (Fläche 0) wäre
    /// die Folge. Die beiden in der Praxis dominanten Auslöser (Punkt exakt auf einer inneren Kante
    /// bzw. exakt auf einer Hüllkante) behandelt <see cref="InsertPoint"/> inzwischen selbst per
    /// Kanten-Split bzw. Ghost-Aufnahme; übrig bleiben exotische Restfälle, die der Aufrufer
    /// (<see cref="SurfaceCheck"/>) als Fehlschlag (<c>SurfaceError.InvalidTopology</c>) behandelt.
    /// </returns>
    public static bool TryCreate(ReadOnlySpan<Vector128<long>> uniqueGridPoints, out Triangulation? triangulation)
    {
        var t = new Triangulation(uniqueGridPoints);
        t.BuildInitialMesh(0, 1, 2);
        for (int i = 3; i < uniqueGridPoints.Length; i++)
        {
            if (!t.InsertPoint(i))
            {
                triangulation = null;
                return false;
            }
        }
        triangulation = t;
        return true;
    }

    /// <summary>
    /// Legt das Startdreieck (v0,v1,v2), CCW) sowie die drei umgebenden Ghost-Dreiecke an, die
    /// gemeinsam den gesamten unbeschränkten Rand um das Startdreieck herum abdecken.
    /// </summary>
    private void BuildInitialMesh(int v0, int v1, int v2)
    {
        int g = GhostVertex;
        int t0 = NewTriangle(v0, v1, v2);
        int g0 = NewTriangle(v1, v0, g);
        int g1 = NewTriangle(v2, v1, g);
        int g2 = NewTriangle(v0, v2, g);

        SetTwin((t0 * 3) + 0, (g0 * 3) + 0);
        SetTwin((t0 * 3) + 1, (g1 * 3) + 0);
        SetTwin((t0 * 3) + 2, (g2 * 3) + 0);

        // Ghost-Fan um den unendlichen Vertex: g_i.edge1 (src_i -> GHOST) <-> g_(i-1).edge2 (GHOST -> src_i)
        SetTwin((g0 * 3) + 1, (g2 * 3) + 2);
        SetTwin((g1 * 3) + 1, (g0 * 3) + 2);
        SetTwin((g2 * 3) + 1, (g1 * 3) + 2);

        _vertexIncident[v0] = (t0 * 3) + 0;
        _vertexIncident[v1] = (t0 * 3) + 1;
        _vertexIncident[v2] = (t0 * 3) + 2;

        _lastTriangle = t0;
    }

    private int NewTriangle(int a, int b, int c)
    {
        int t;
        if (_freeTriangles.Count > 0)
        {
            t = _freeTriangles.Pop();
            _deletedTriangles.Remove(t);
            int baseE = t * 3;
            _triVerts[baseE] = a;
            _triVerts[baseE + 1] = b;
            _triVerts[baseE + 2] = c;
        }
        else
        {
            t = _triVerts.Count / 3;
            _triVerts.Add(a);
            _triVerts.Add(b);
            _triVerts.Add(c);
            _triOpp.Add(-1);
            _triOpp.Add(-1);
            _triOpp.Add(-1);
        }
        return t;
    }

    private void DeleteTriangle(int t)
    {
        _deletedTriangles.Add(t);
        _freeTriangles.Push(t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextEdge(int e) => (e - (e % 3)) + NextCorner[e % 3];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PrevEdge(int e) => (e - (e % 3)) + PrevCorner[e % 3];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TriangleOf(int e) => e / 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Origin(int e) => _triVerts[e];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Dest(int e) => _triVerts[NextEdge(e)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Twin(int e) => _triOpp[e];

    /// <summary>Rotiert eine ausgehende Halbkante einen Schritt weiter um ihren Ursprungs-Vertex (analog <see cref="Core.SubHalfEdge.Right"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RightOf(int e) => NextEdge(Twin(e));

    /// <summary>Rotiert eine ausgehende Halbkante einen Schritt zurück um ihren Ursprungs-Vertex (analog <see cref="Core.SubHalfEdge.Left"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int LeftOf(int e) => Twin(PrevEdge(e));

    private void SetTwin(int e, int twin)
    {
        _triOpp[e] = twin;
        _triOpp[twin] = e;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsGhost(int vertex) => vertex == GhostVertex;

    private bool IsGhostTriangle(int t)
    {
        int baseE = t * 3;
        return IsGhost(_triVerts[baseE]) || IsGhost(_triVerts[baseE + 1]) || IsGhost(_triVerts[baseE + 2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (Vector128<long> src, Vector128<long> tgt) Segment(int e) => (_points[Origin(e)], _points[Dest(e)]);

    /// <summary>
    /// Rotiert von <paramref name="e"/> aus so lange über <see cref="RightOf"/> weiter, bis eine
    /// Kante gefunden ist, die NICHT auf den Ghost-Vertex zeigt — Randkanten a-&gt;GHOST hätten sonst
    /// eine bedeutungslose Koordinate als Ziel (siehe <see cref="Triangulation"/>-Klassenkommentar).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SkipGhost(int e)
    {
        while (IsGhost(Dest(e))) e = RightOf(e);
        return e;
    }

    /// <summary>
    /// Markiert NUR die gerichtete Kante <paramref name="e"/> als fixiert — bewusst nicht auch ihren
    /// Twin (anders als z. B. <see cref="MarkFixed"/>-Aufrufer vielleicht vermuten würden): die
    /// Winding-Number-Klassifizierung (<see cref="ClassifyFaces"/>) braucht genau diese gerichtete
    /// Asymmetrie (welche der beiden Richtungen fixiert ist, kodiert die Randlauf-Richtung des
    /// Eingabepolygons), analog zu <c>Partition.HalfEdge.IsFixed</c> im DCEL-Original, wo
    /// ebenfalls nur eine der beiden <c>HalfEdge</c>-Richtungen gesetzt wird. Prüfungen, ob eine
    /// Kante überhaupt (in irgendeiner Richtung) constrained ist, müssen deshalb explizit
    /// <c>IsFixedEdge(e) || IsFixedEdge(Twin(e))</c> prüfen (siehe <see cref="FlipSide"/>).
    /// </summary>
    private void MarkFixed(int e)
    {
        _fixedEdges.Add(e);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsFixedEdge(int e) => _fixedEdges.Contains(e);

    /// <summary>
    /// Findet die aktuell existierende Kante zwischen zwei echten Vertices (in beliebiger Richtung),
    /// per Stern-Rotation um <paramref name="a"/>. Nötig, weil Kanten-Ids in dieser Array-Struktur
    /// rein positionell (Dreieck×Ecke) sind: ein Flip verschiebt eine Kante ggf. auf einen anderen
    /// Slot, ihr Vertex-Paar bleibt aber stabil — Aufrufer, die eine Kante über mehrere Flips hinweg
    /// referenzieren wollen (siehe <see cref="TryClearSegmentPath"/>), müssen deshalb über das
    /// Vertex-Paar statt über eine rohe Kanten-Id verweisen.
    /// </summary>
    private int FindEdge(int a, int b)
    {
        int start = SkipGhost(_vertexIncident[a]);
        int curr = start;
        int guard = TriangleCount + 16;
        do
        {
            if (Dest(curr) == b) return curr;
            curr = SkipGhost(RightOf(curr));
        } while (curr != start && guard-- > 0);

        throw new InvalidOperationException(
            $"FindEdge: no edge between vertices {a} and {b} found (corrupted topology or stale reference).");
    }

    /// <summary>
    /// Konsistenzprüfung (Twin-Bidirektionalität, CCW-Orientierung echter Dreiecke, Delaunay
    /// außerhalb fixierter Kanten). Nur für Debugging/Selbsttests gedacht.
    /// </summary>
    public bool IsValid(out List<string> errors)
    {
        errors = [];
        int triCount = TriangleCount;
        for (int t = 0; t < triCount; t++)
        {
            if (_deletedTriangles.Contains(t)) continue;
            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int e = baseE + c;
                int twin = _triOpp[e];
                if (twin < 0 || _triOpp[twin] != e)
                {
                    errors.Add($"Edge {e} has inconsistent twin {twin}.");
                    continue;
                }
                int a = Origin(e), b = Dest(e);
                int twinA = Origin(twin), twinB = Dest(twin);
                if (a != twinB || b != twinA)
                {
                    errors.Add($"Edge {e} ({a}->{b}) and its twin {twin} ({twinA}->{twinB}) do not match endpoints.");
                }
            }

            if (!IsGhostTriangle(t))
            {
                var pa = _points[_triVerts[baseE]];
                var pb = _points[_triVerts[baseE + 1]];
                var pc = _points[_triVerts[baseE + 2]];
                if (!IsCCW(pa, pb, pc))
                {
                    errors.Add($"Triangle {t} is not CCW oriented.");
                }
            }
        }

        return errors.Count == 0;
    }
}

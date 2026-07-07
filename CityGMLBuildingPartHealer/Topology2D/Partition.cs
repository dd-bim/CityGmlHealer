using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlGeometry;

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;


/// <summary>
/// Halbkanten-basierte (DCEL) 2D-Topologie einer einzelnen Surface. Koordinaten werden auf ein
/// ganzzahliges Raster skaliert (<see cref="TryDetermineGridScale"/>), damit Orientierungs-/
/// Schnitttests exakt (überlauffrei in <c>long</c>/<c>Int128</c>, siehe <c>VectorExtensions</c>)
/// statt gleitkomma-approximiert ausgeführt werden können. Schnittpunkte auf Kanten werden nicht
/// sofort als neue Ganzzahl-Vertices materialisiert, sondern als exakte <see cref="Fraction"/>-
/// Position über <see cref="SubVertex"/>/<see cref="SubHalfEdge"/> gehalten — das erlaubt, ein
/// bereits trianguliertes Gebiet nachträglich mit einem Constraint-Segment zu schneiden, ohne die
/// zugrunde liegende Ganzzahl-Triangulation zu verfälschen.
/// Partial class über <c>Partition.cs</c> (Konstruktion, DCEL-Grundoperationen),
/// <c>.Helper.cs</c> (Raster-Skalierung, Dedup, Erst-Dreieck), <c>.Triangulation.cs</c>
/// (inkrementelle Delaunay-Einfügung, Constraint-Vorbereitung, Kantenflips),
/// <c>.Reconstruction.cs</c> (Constraint-Segment einfügen inkl. Facet-Splitting),
/// <c>.Topology.cs</c> (Face-Klassifizierung per Winding-Number, Randring-Extraktion) und
/// <c>.Visualization.cs</c> (Orientierungstests, Debug-SVG-Export).
/// </summary>
public sealed partial class Partition
{
    #region Constants and fields

    /// <summary>
    /// Obergrenze für Ganzzahl-Rasterkoordinaten. Exakt so gewählt, dass die <c>long</c>-basierten
    /// Orientierungsprädikate (<c>IsCCW</c>, <c>DeterminantSign</c>, <c>OtherCrossesLine</c> usw.
    /// in <c>VectorExtensions</c>) bei Koordinaten in <c>[0, MaxCoordinate]</c> mit einer Marge
    /// von ca. 1,7×10^10 unterhalb <see cref="long.MaxValue"/> bleiben — <b>nicht ohne erneute
    /// Prüfung dieser Rechnung vergrößern</b>. <see cref="TryDetermineGridScale"/> erzwingt diese
    /// Grenze aktiv, unabhängig von der tatsächlichen räumlichen Ausdehnung der Eingabegeometrie.
    /// </summary>
    public const int MaxCoordinate = int.MaxValue - 1;

    // Instanzbasiert statt statisch: Ein geteilter statischer Random hätte die Tie-Break-
    // Entscheidungen bei degenerierten Punkteinfügungen (siehe InsertPoint) vom Zustand ALLER
    // zuvor in diesem Prozess erzeugten Partition-Instanzen abhängig gemacht — dieselbe
    // Gebäudegeometrie hätte je nach Position im Batch-Lauf unterschiedliche (wenn auch nicht
    // falsche) Ergebnisse liefern können. Mit einer Instanz pro Partition ist das Ergebnis nur
    // noch von der Eingabegeometrie abhängig, nicht mehr von der Batch-Reihenfolge/-größe.
    private readonly Random RandomInstance = new(1);

    private bool RandomNext => RandomInstance.Next(2) == 0;

    /// <summary>The special exterior face.</summary>
    public readonly Face Exterior;

    public readonly Vector128<double> ScaleToIntegerVector;
    public readonly Vector128<double> ScaleToDoubleVector;

    public readonly Vector128<double> MinVector;
    public readonly Vector128<double> MaxVector;

    //public readonly Dictionary<Vector128<long>, Vertex> VertexLookup;
    public List<Vertex> Vertices;
    public List<SubVertex> SubVertices;
    public List<HalfEdge> HalfEdges;
    public List<SubHalfEdge> SubHalfEdges;
    public List<Face> Faces;

    private int _startSubHalfEdgeId;
    private readonly List<HalfEdge> _halfEdgeListCache;
    private readonly Queue<HalfEdge> _halfEdgeQueueCache;
    private readonly HashSet<HalfEdge> _halfEdgeSetCache;
    private readonly Queue<SubHalfEdge> _subHalfEdgeQueueCache;
    private readonly HashSet<SubHalfEdge> _subHalfEdgeSetCache;
    private readonly Queue<Face> _faceQueueCache;
    private readonly HashSet<Face> _faceSetCache;
    //private readonly FastBitSet.Builder _halfEdgeCacheSet;
    private readonly List<(SubHalfEdge a, Fraction bPos, SubHalfEdge b)> _subsegmentCache;
    private readonly List<Face> _faceLevelListCache;
    private readonly List<Face> _faceNextLevelListCache;
    private readonly List<int> _faceTouchedIdsCache;
    private int[] _faceWindingCache;
    private int[] _faceNextWindingCache;

    //private int _usedCorners = 0;

    public bool IsTriangulation { get; private set; }

    #endregion

    #region Construction

    private Partition(int pointCount,
        Vector128<double> min,
        Vector128<double> max,
        Vector128<double> scaleToInteger,
        Vector128<double> scaleToDouble)
    {
        ScaleToDoubleVector = scaleToDouble;
        ScaleToIntegerVector = scaleToInteger;
        MinVector = min;
        MaxVector = max;


        int vCapacity = pointCount;         // Points
        int hCapacity = (vCapacity * 6) - 6;   // 6 * V - 6
        int fCapacity = (2 * vCapacity) - 1;// 2 * V - 1 (1 exterior fId)         

        //VertexLookup = new Dictionary<Vector128<long>, Vertex>(vCapacity);
        Vertices = new List<Vertex>(vCapacity);
        SubVertices = new List<SubVertex>(vCapacity);
        HalfEdges = new List<HalfEdge>(hCapacity);
        SubHalfEdges = new List<SubHalfEdge>(hCapacity);
        Faces = new List<Face>(fCapacity);
        _halfEdgeListCache = new List<HalfEdge>(16);
        _halfEdgeQueueCache = new Queue<HalfEdge>(16);
        _halfEdgeSetCache = new HashSet<HalfEdge>(16);
        _subHalfEdgeQueueCache = new Queue<SubHalfEdge>(16);
        _subHalfEdgeSetCache = new HashSet<SubHalfEdge>(16);
        _subsegmentCache = new List<(SubHalfEdge a, Fraction bPos, SubHalfEdge b)>(16);
        _faceQueueCache = new Queue<Face>(16);
        _faceSetCache = new HashSet<Face>(16);
        _faceLevelListCache = new List<Face>(16);
        _faceNextLevelListCache = new List<Face>(16);
        _faceTouchedIdsCache = new List<int>(16);
        _faceWindingCache = new int[fCapacity];
        _faceNextWindingCache = new int[fCapacity];

        Exterior = new Face(0);
        Faces.Add(Exterior);

        _startSubHalfEdgeId = -1;

        IsTriangulation = true;
    }

    /// <summary>Komfort-Overload: bestimmt die Rasterskalierung selbst und delegiert an die Haupt-Overload.</summary>
    internal static bool TryCreate(in Precision precision,
        ReadOnlySpan<Vector128<double>> points,
        Vector128<double> min,
        Vector128<double> max,
        out double deduplicationTolerance,
        out Partition? partition,
        out int[] mapping)
    {
        if (!TryDetermineGridScale(min, max, precision.PointThreshold,
            out var scaleToInteger, out var scaleToDouble,
            out deduplicationTolerance))
        {
            partition = null;
            mapping = [];
            return false;
        }
        return TryCreate(points, min, max, scaleToInteger, scaleToDouble, deduplicationTolerance, out partition, out mapping);
    }

    /// <summary>
    /// Dedupliziert die Eingabepunkte im Ganzzahl-Raster, baut daraus das Startdreieck und fügt
    /// alle übrigen Punkte einzeln per Punkt-Lokalisierung + lokalem Delaunay-Flip ein
    /// (<see cref="InsertPoint"/>) — das Ergebnis ist eine unconstrained Delaunay-Triangulation
    /// des deduplizierten Punktesatzes, noch ohne Randkanten-Constraints.
    /// </summary>
    /// <param name="mapping">Bildet jeden ursprünglichen Punktindex auf seinen (nach Dedup) finalen Index in <see cref="Vertices"/> ab.</param>
    internal static bool TryCreate(ReadOnlySpan<Vector128<double>> points,
        Vector128<double> min,
        Vector128<double> max,
        Vector128<double> scaleToInteger,
        Vector128<double> scaleToDouble,
        double deduplicationTolerance,
        out Partition? partition,
        out int[] mapping)
    {
        if (points.Length < 3)
        {
            partition = null;
            mapping = [];
            return false;
        }
        // deduplicate coincident points; each cluster keeps its first original point
        if (!DeduplicateAndSortFirstFace(points, min, scaleToInteger, deduplicationTolerance, out var uniquePoints, out mapping))
        {
            partition = null;
            mapping = [];
            return false;
        }

        // Create partition and initial triangle from the first three unique points
        partition = new Partition(uniquePoints.Length, min, max, scaleToInteger, scaleToDouble);
        var va = partition.CreateVertex(uniquePoints[0]);
        var vb = partition.CreateVertex(uniquePoints[1]);
        var vc = partition.CreateVertex(uniquePoints[2]);
        var ab = partition.CreateHalfEdge(va, vb).FirstSub;
        var bc = partition.CreateHalfEdge(vb, vc).FirstSub;
        var ca = partition.CreateHalfEdge(vc, va).FirstSub;
        partition.CreateFace(ab, bc, ca);
        SetFace(partition.Exterior, ab.Twin, ca.Twin, bc.Twin);
        partition._startSubHalfEdgeId = ab.Id;

#if false
        partition.WriteSvg("initial.svg", []);
#endif

        for (int i = 3; i < uniquePoints.Length; i++)
        {
            partition.InsertPoint(uniquePoints[i]);
#if false
            partition.WriteSvg($"insert_{i}.svg", []);
#endif
        }

        return true;
    }

    /// <summary>Legt einen echten Ganzzahl-<see cref="Vertex"/> samt seines zugehörigen <see cref="SubVertex"/> (Position 0, also deckungsgleich) an.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vertex CreateVertex(Vector128<long> coordinate)
    {
        var v = new Vertex(Vertices.Count) { Coordinate = coordinate };
        var sv = new SubVertex(SubVertices.Count) { Vertex = v, Point = coordinate.ToGlobalDouble(MinVector, ScaleToDoubleVector) };
        v.SubVertex = sv;
        Vertices.Add(v);
        SubVertices.Add(sv);
        //VertexLookup[coordinate] = v;
        return v;
    }

    /// <summary>Legt einen freistehenden <see cref="SubVertex"/> ohne zugehörigen Ganzzahl-<see cref="Vertex"/> an (z. B. für einen Constraint-Schnittpunkt).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SubVertex CreateSubVertex(Vector128<double> point)
    {
        var sv = new SubVertex(SubVertices.Count) { Point = point };
        SubVertices.Add(sv);
        return sv;
    }

    /// <summary>
    /// Legt ein Halbkanten-Paar a→b/b→a samt je einer initialen <see cref="SubHalfEdge"/>
    /// (Position 0..1, deckungsgleich mit der ganzen Kante) an und verdrahtet Twin-/FirstSub-/
    /// Incident-Referenzen.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HalfEdge CreateHalfEdge(Vertex a, Vertex b)
    {
        var he = new HalfEdge(HalfEdges.Count) { Origin = a };
        var tw = new HalfEdge(HalfEdges.Count + 1) { Origin = b, Twin = he };
        var she = new SubHalfEdge(SubHalfEdges.Count) { Origin = a.SubVertex, Parent = he, Position = Fraction.Zero };
        var stw = new SubHalfEdge(SubHalfEdges.Count + 1) { Origin = b.SubVertex, Parent = tw, Position = Fraction.Zero, Twin = she };

        she.Twin = stw;
        he.Twin = tw;
        he.FirstSub = she;
        tw.FirstSub = stw;
        a.SubVertex.Incident = she;
        b.SubVertex.Incident = stw;

        HalfEdges.Add(he);
        HalfEdges.Add(tw);
        SubHalfEdges.Add(she);
        SubHalfEdges.Add(stw);

        return he;
    }

    /// <summary>Legt ein SubHalfEdge-Paar an, das einen Abschnitt der übergeordneten <paramref name="parent"/>-Kante zwischen den Positionen <paramref name="posA"/>/<paramref name="posB"/> repräsentiert (Kanten-Split).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SubHalfEdge CreateSubHalfEdge(SubVertex a, Fraction posA, SubVertex b, Fraction posB, HalfEdge parent)
    {
        var she = new SubHalfEdge(SubHalfEdges.Count) { Origin = a, Parent = parent, Position = posA };
        var stw = new SubHalfEdge(SubHalfEdges.Count + 1) { Origin = b, Parent = parent.Twin, Position = posB, Twin = she };
        she.Twin = stw;
        a.Incident = she;
        b.Incident = stw;
        SubHalfEdges.Add(she);
        SubHalfEdges.Add(stw);
        return she;
    }

    /// <summary>Legt eine neue Face an und verkettet die übergebenen SubHalfEdges (in Reihenfolge) zu ihrem Rand.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Face CreateFace(params SubHalfEdge[] shes)
    {
        var f = new Face(Faces.Count);
        SetFace(f, shes);
        Faces.Add(f);
        return f;
    }

    /// <summary>Weist einer bestehenden Face einen neuen, explizit als Liste gegebenen Rand zu (z. B. beim Umbau eines Dreiecks in ein Viereck).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetFace(Face face, params SubHalfEdge[] shes)
    {
        face.Anchor = shes[0];
        var prev = shes[^1];
        for (int i = 0; i < shes.Length; i++)
        {
            var curr = shes[i];
            curr.Face = face;
            curr.Prev = prev;
            prev.Next = curr;
            prev = curr;
        }
    }

    /// <summary>Legt eine neue Face an, deren Rand bereits über <c>Next</c>-Verkettung ab <paramref name="anchor"/> feststeht (z. B. bei der initialen Exterior-Face).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Face CreateFace(SubHalfEdge anchor)
    {
        var f = new Face(Faces.Count);
        SetFace(f, anchor);
        Faces.Add(f);
        return f;
    }

    /// <summary>Weist die Face jeder SubHalfEdge im bereits per <c>Next</c> verketteten Ring ab <paramref name="anchor"/> zu.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetFace(Face face, SubHalfEdge anchor)
    {
        face.Anchor = anchor;
        var curr = anchor;
        do
        {
            curr.Face = face;
            curr = curr.Next;
        } while (curr != anchor);
    }

    //[MethodImpl(MethodImplOptions.AggressiveInlining)]
    //public bool ExistsOrNew(Vector128<long> coordinate, out Vertex v)
    //{
    //    // Suche im existierenden Bereich
    //    if(VertexLookup.TryGetValue(coordinate, out var tv))
    //    {
    //        v = tv;
    //        if (v.Id < 4)
    //        {
    //            _usedCorners |= (1 << v.Id); // Markiere die Ecke
    //        }
    //        return true;
    //    }
    //    v = CreateVertex(coordinate);
    //    return false;
    //}

    /// <summary>Berechnet die globalen Gleitkomma-Koordinaten eines exakten (<see cref="Fraction"/>) Punkts auf der Kante src→tgt.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> PointAt(Fraction position, Vector128<long> src, Vector128<long> tgt)
    {
        var ploc = position.PointAt(src, tgt);
        return Vector128.FusedMultiplyAdd(ploc, ScaleToDoubleVector, MinVector);
    }

    /// <summary>
    /// Konsistenzprüfung der gesamten DCEL (Twin-/Prev-Next-/Face-/Incident-Zyklen). Nur für
    /// Debugging/Tests gedacht — nicht Teil des regulären Heilungspfads.
    /// </summary>
    public bool IsValid(out List<string> errors)
    {
        errors = [];
        // Check for consistent twin relationships
        foreach (var he in HalfEdges)
        {
            if (he.Origin == null)
            {
                errors.Add($"HalfEdge with null origin found.");
                continue;
            }
            if (he.Twin == null || he.Twin.Twin != he)
            {
                errors.Add($"HalfEdge from {he.Origin.Point} to {he.Destination.Point} has inconsistent twin relationship.");
            }
            if (he.FirstSub == null)
            {
                errors.Add($"HalfEdge from {he.Origin.Point} to {he.Destination.Point} has no first sub-halfedge.");
            }
            else if (he.FirstSub.Parent != he)
            {
                errors.Add($"HalfEdge from {he.Origin.Point} to {he.Destination.Point} has first sub-halfedge with inconsistent parent reference.");
            }
        }
        // Check for consistent face assignments
        foreach (var she in SubHalfEdges)
        {
            if (she.Origin == null)
            {
                errors.Add($"SubHalfEdge with null origin found.");
                continue;
            }
            if (she.Position.IsNaN)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has NaN position.");
            }
            if (she.Prev == null)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has null Prev reference.");
            }
            else if (she.Prev.Next != she)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has inconsistent Prev/Next relationship.");
            }
            if (she.Next == null)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has null Next reference.");
            }
            if (she.Twin == null || she.Twin.Twin != she)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has inconsistent twin relationship.");
            }
            if (she.Parent == null)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has null parent reference.");
            }
            if (she.Face == null)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has no assigned face.");
            }

        }
        // Check for consistent vertex-subvertex relationships
        foreach (var v in Vertices)
        {
            if (v.SubVertex == null || v.SubVertex.Vertex != v)
            {
                errors.Add($"Vertex at {v.Coordinate} has inconsistent subvertex relationship.");
            }
        }

        foreach (var sv in SubVertices)
        {
            if (sv.Vertex != null && sv.Vertex.SubVertex != sv)
            {
                errors.Add($"SubVertex at {sv.Point} has inconsistent vertex relationship.");
            }
            if (sv.Incident == null || sv.Incident.Origin != sv)
            {
                errors.Add($"SubVertex at {sv.Point} has inconsistent incident halfedge relationship.");
                continue;
            }
            var curr = sv.Incident;
            int guard = SubHalfEdges.Count; // Prevent infinite loops in case of cycles
            do
            {
                if (curr.Origin != sv)
                {
                    errors.Add($"SubVertex at {sv.Point} has inconsistent incident halfedge relationship at halfedge from {curr.Origin.Point} to {curr.Destination.Point}.");
                    break;
                }
                curr = curr.Twin.Next;
            } while (curr != sv.Incident && guard-- > 0);
            if (guard <= 0)
            {
                errors.Add($"SubVertex at {sv.Point} has a cycle in its incident halfedge relationships.");
            }
        }

        foreach (var f in Faces)
        {
            if (f.Anchor == null)
            {
                errors.Add($"Face with null anchor found.");
                continue;
            }
            var curr = f.Anchor;
            int guard = SubHalfEdges.Count; // Prevent infinite loops in case of cycles
            do
            {
                if (curr.Face != f)
                {
                    errors.Add($"Face with anchor at {f.Anchor.Origin.Point} has inconsistent face assignment in its boundary.");
                    break;
                }
                curr = curr.Next;
            } while (curr != f.Anchor && guard-- > 0);
            if (guard <= 0)
            {
                errors.Add($"Face with anchor at {f.Anchor.Origin.Point} has a cycle in its boundary.");
            }
        }

        return errors.Count == 0;
    }

    #endregion
}

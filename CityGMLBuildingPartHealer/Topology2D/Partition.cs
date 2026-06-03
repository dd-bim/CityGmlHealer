using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlGeometry;

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;


public sealed partial class Partition
{
    #region Constants and fields

    public const int MaxCoordinate = int.MaxValue - 1;

    private static readonly Random RandomInstance = new(1);

    private static bool RandomNext => RandomInstance.Next(2) == 0;

    /// <summary>The special exterior face.</summary>
    public readonly Face Exterior;

    public readonly Vector128<double> ScaleToIntegerVector;
    public readonly Vector128<double> ScaleToDoubleVector;

    public readonly Vector128<double> MinVector;
    public readonly Vector128<double> MaxVector;

    public readonly Dictionary<Vector128<long>, Vertex> VertexLookup;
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

    private int _usedCorners = 0;

    public bool IsTriangulation { get; private set; }

    #endregion

    #region Construction

    /// <summary>
    /// Initializes aId new partition builder with aId rectangular bounding box.
    /// Creates four corner vertices and two initial triangles dividing the rectangle.
    /// </summary>
    /// <remarks>
    /// Initial topology with right-handed Cartesian coordinates (y-axis points upward):
    /// <code>
    ///   tl(0,RangeY)----------tr(RangeX,RangeY)
    ///               |       /|
    ///               |  2   / |
    ///               |     /  |
    ///               |    /   |
    ///               |   /    |  Face 0 (Exterior) surrounds 
    ///               |  /  1  |  the rectangle clockwise
    ///               | /      |
    ///        bl(0,0)----------br(RangeX,0)
    /// </code>
    /// Face 1 (interior): bl?tr?tl (counter-clockwise)
    /// Face 2 (interior): tr?bl?br (counter-clockwise)
    /// Shared diagonal edge: bl?tr (HalfEdges 8?9)
    /// </remarks>
    internal Partition(int pointCount, 
        Vector128<double> min, 
        Vector128<double> max,
        Vector128<double> scaleToInteger,
        Vector128<double> scaleToDouble,
        Vector128<long> maxIntegerCoords)
    {
        ScaleToDoubleVector = scaleToDouble;
        ScaleToIntegerVector = scaleToInteger;
        MinVector = min;
        MaxVector = max;


        const int h = 4; // hull edges, and also corner vertices for bounding box
        int vCapacity = pointCount + h;         // Points + 4 corner vertices for bounding box
        int hCapacity = (vCapacity * 6) - 14;   // 6 * V - 6 - 2 * h (h = 4 hull edges)
        int fCapacity = (2 * vCapacity) - 1 - h;// 2 * V - 1 - h (h = 4 hull edges, 1 exterior fId)         

        VertexLookup = new Dictionary<Vector128<long>, Vertex>(vCapacity);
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

        // Create bounding box corner vertices (right-handed Cartesian: y-axis points upward)
        var v0 = CreateVertex(Vector128.Create(0, 0));                                             // bl = bottom-left
        var v1 = CreateVertex(maxIntegerCoords.WithElement(1, 0)); // br = bottom-right
        var v2 = CreateVertex(maxIntegerCoords);   // tr = top-right
        var v3 = CreateVertex(maxIntegerCoords.WithElement(0, 0)); // tl = top-left
        // SubVertices correspond 1:1 to VertexSums at initialization

        // --- Face 0 (Exterior: v0 -> v3 -> v2 -> v1 -> v0) CW ---
        // --- Face 1 (Unten-Rechts: v0 -> v1 -> v2) CCW ---
        // --- Face 2 (Oben-Links: v0 -> v2 -> v3) CCW ---

        var h0 = CreateHalfEdge(v0, v1);
        var h1 = h0.Twin;
        var h2 = CreateHalfEdge(v1, v2);
        var h3 = h2.Twin;
        var h4 = CreateHalfEdge(v2, v3);
        var h5 = h4.Twin;
        var h6 = CreateHalfEdge(v3, v0);
        var h7 = h6.Twin;
        var h8 = CreateHalfEdge(v0, v2);
        var h9 = h8.Twin;
        var sh0 = h0.FirstSub;
        var sh1 = h1.FirstSub;
        var sh2 = h2.FirstSub;
        var sh3 = h3.FirstSub;
        var sh4 = h4.FirstSub;
        var sh5 = h5.FirstSub;
        var sh6 = h6.FirstSub;
        var sh7 = h7.FirstSub;
        var sh8 = h8.FirstSub;
        var sh9 = h9.FirstSub;

        Exterior = CreateFace(sh1, sh7, sh5, sh3);
        CreateFace(sh9, sh0, sh2);
        CreateFace(sh8, sh4, sh6);

        _startSubHalfEdgeId = sh8.Id;

        IsTriangulation = true;
    }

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

        VertexLookup = new Dictionary<Vector128<long>, Vertex>(vCapacity);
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
            out deduplicationTolerance, out var maxIntegerCoords))
        {
            partition = null;
            mapping = [];
            return false;
        }
        return TryCreate(points, min, max, scaleToInteger, scaleToDouble, maxIntegerCoords, deduplicationTolerance, out partition, out mapping);
    }

    internal static bool TryCreate(ReadOnlySpan<Vector128<double>> points, 
        Vector128<double> min, 
        Vector128<double> max, 
        Vector128<double> scaleToInteger,
        Vector128<double> scaleToDouble,
        Vector128<long> maxIntegerCoords,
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
        // deduplicate points and average their positions, to avoid issues with coincident points
        var uniquePoints = DeduplicateAndAverage(points, min, scaleToInteger, deduplicationTolerance, out mapping);
        if (uniquePoints.Length < 3)
        {
            partition = null;
            mapping = [];
            return false;
        }

        partition = new Partition(uniquePoints.Length, min, max, scaleToInteger, scaleToDouble);

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vertex CreateVertex(Vector128<long> coordinate)
    {
        var v = new Vertex(Vertices.Count) { Coordinate = coordinate };
        var sv = new SubVertex(SubVertices.Count) { Vertex = v, Point = coordinate.ToGlobalDouble(MinVector, ScaleToDoubleVector) };
        v.SubVertex = sv;
        Vertices.Add(v);
        SubVertices.Add(sv);
        VertexLookup[coordinate] = v;
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SubVertex CreateSubVertex(Vector128<double> point)
    {
        var sv = new SubVertex(SubVertices.Count) { Point = point };
        SubVertices.Add(sv);
        return sv;
    }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Face CreateFace(params SubHalfEdge[] shes)
    {
        var f = new Face(Faces.Count);
        SetFace(f, shes);
        Faces.Add(f);
        return f;
    }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Face CreateFace(SubHalfEdge anchor)
    {
        var f = new Face(Faces.Count);
        SetFace(f, anchor);
        Faces.Add(f);
        return f;
    }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ExistsOrNew(Vector128<long> coordinate, out Vertex v)
    {
        // Suche im existierenden Bereich
        if(VertexLookup.TryGetValue(coordinate, out var tv))
        {
            v = tv;
            if (v.Id < 4)
            {
                _usedCorners |= (1 << v.Id); // Markiere die Ecke
            }
            return true;
        }
        v = CreateVertex(coordinate);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> PointAt(Fraction position, Vector128<long> src, Vector128<long> tgt)
    {
        var ploc = position.PointAt(src, tgt);
        return Vector128.FusedMultiplyAdd(ploc, ScaleToDoubleVector, MinVector);
    }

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
            else if(she.Prev.Next != she)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has inconsistent Prev/Next relationship.");
            }
            if (she.Next == null)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has null Next reference.");
            }
            if(she.Twin == null || she.Twin.Twin != she)
            {
                errors.Add($"SubHalfEdge from {she.Origin.Point} to {she.Destination.Point} has inconsistent twin relationship.");
            }
            if(she.Parent == null)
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

        foreach(var sv in SubVertices)
        {
            if (sv.Vertex != null && sv.Vertex.SubVertex != sv)
            {
                errors.Add($"SubVertex at {sv.Point} has inconsistent vertex relationship.");
            }
            if(sv.Incident == null || sv.Incident.Origin != sv)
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
            if(guard <= 0)
            {
                errors.Add($"SubVertex at {sv.Point} has a cycle in its incident halfedge relationships.");
            }
        }

        foreach(var f in Faces)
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


using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlGeometry;

using System.Collections;
using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;

public sealed partial class Partition
{

    #region InsertPoint

    public Vertex InsertPoint(Vector128<long> coordinate)
    {
        if (!IsTriangulation) throw new ArgumentException("Partition must be in triangulation mode to insert points.");

        var vertex = CreateVertex(coordinate);

        // Start coordinate location walk from cached position
        var ab = SubHalfEdges[_startSubHalfEdgeId];
        int abSign = SideSign(ab, coordinate);

        // Ensure we start from a half-edge with the coordinate on the left
        if (abSign < 0)
        {
            abSign = -abSign;
            ab = ab.Twin;
        }

        bool searching = true;
        while (searching)
        {
            searching = false;

            
            if (ab.Face == Exterior)
            {
                if(abSign == 0)
                {
                    // Avoid exterior faces when on boundary
                    ab = ab.Twin;
                }
                else if (abSign == 1)
                {
                    // Point outside triangulation - extend triangle from edge
                    var (forward, reverse) =ExtendTriangle(ab, vertex);
#if false
                    WriteSvg("after_extension.svg", []);
#endif
                    var curr = forward;
                    while(CloseIfConcave(curr, out var ac))
                    {
#if false
                        WriteSvg("after_concave_f.svg", []);
#endif
                        curr = ac;
                    }
                    curr = reverse;
                    while (CloseIfConcave(curr, out var ac))
                    {
                        curr = ac.Prev;
#if false
                        WriteSvg("after_concave_r.svg", []);
#endif
                    }
                    break;
                }
            }

            var bc = ab.Next;
            var ca = bc.Next;
            int bcSign = SideSign(bc, coordinate);
            int caSign = SideSign(ca, coordinate);

            // Determine coordinate location and split accordingly
            switch (abSign, bcSign, caSign)
            {
                case (1, 1, 1):
                    // Point inside triangle - split triangle
                    SplitTriangle(ab.Face, vertex);
                    break;
                case (0, 1, 1):
                    // Point on edge abId - split edge
                    SplitHalfedge(ab, vertex);
                    break;
                case (1, 0, 1):
                    // Point on edge bc - split edge
                    SplitHalfedge(bc, vertex);
                    break;
                case (1, 1, 0):
                    // Point on edge ca - split edge
                    SplitHalfedge(ca, vertex);
                    break;
                case (_, _, 1):
                    // Point outside triangle via bc - continue walk
                    searching = true;
                    ab = bc.Twin;
                    abSign = -bcSign;
                    break;
                case (_, 1, _):
                    // Point outside triangle via ca - continue walk
                    searching = true;
                    ab = ca.Twin;
                    abSign = -caSign;
                    break;
                default:
                    // Degenerate case - choose random direction to avoid getting stuck
                    searching = true;
                    if (RandomNext)
                    {
                        ab = bc.Twin;
                        abSign = -bcSign;
                    }
                    else
                    {
                        ab = ca.Twin;
                        abSign = -caSign;
                    }
                    break;
            }
        }

        // Cache starting position for next insertion
        _startSubHalfEdgeId = ab.Face != Exterior ? ab.Id : ab.Twin.Id;
#if false
        WriteSvg($"insert_{Vertices.Count}.svg", []);
#endif
        return vertex;
    }

    private (SubHalfEdge forward, SubHalfEdge reverse) ExtendTriangle(SubHalfEdge ab, Vertex v)
    {
        var ba = ab.Twin;
        var abNext = ab.Next;
        var abPrev = ab.Prev;
        var a = ab.Origin.Vertex!;
        var b = ab.Destination.Vertex!;

        var bv = CreateHalfEdge(b, v).FirstSub;
        var va = CreateHalfEdge(v, a).FirstSub;
        CreateFace(ab, bv, va);
        var av = va.Twin;
        var vb = bv.Twin;
        if(Exterior.Anchor == ab)
        {
            Exterior.Anchor = abPrev;
        }
        abPrev.Next = av;
        av.Prev = abPrev;
        av.Next = vb;
        vb.Prev = av;
        vb.Next = abNext;
        abNext.Prev = vb;
        av.Face = Exterior;
        vb.Face = Exterior;

        var forward = vb;
        var reverse = abPrev;

        _subHalfEdgeQueueCache.Clear();
        _subHalfEdgeSetCache.Clear();
        _subHalfEdgeSetCache.Add(ba);
        _subHalfEdgeQueueCache.Enqueue(ba);
        EnforceDelaunay();
        return (forward, reverse);
    }

    private bool CloseIfConcave(SubHalfEdge ab, out SubHalfEdge ac)
    {
        var bc = ab.Next;
        var abPrev = ab.Prev;
        var bcNext = bc.Next;
        var a = ab.Origin.Vertex!;
        var b = ab.Destination.Vertex!;
        var c = bc.Destination.Vertex!;
        if (!IsCCW(a.Coordinate, b.Coordinate, c.Coordinate))
        {
            ac = ab;
            return false;
        }
        var ba = ab.Twin;
        var cb = bc.Twin;
        var ca = CreateHalfEdge(c, a).FirstSub;
        ac = ca.Twin;
        CreateFace(ab, bc, ca);
        if(Exterior.Anchor == ab || Exterior.Anchor == bc)
        {
            Exterior.Anchor = ac;
        }
        abPrev.Next = ac;
        ac.Prev = abPrev;
        ac.Next = bcNext;
        bcNext.Prev = ac;
        ac.Face = Exterior;
        _subHalfEdgeQueueCache.Clear();
        _subHalfEdgeSetCache.Clear();
        _subHalfEdgeSetCache.Add(ba);
        _subHalfEdgeQueueCache.Enqueue(ba);
        _subHalfEdgeSetCache.Add(cb);
        _subHalfEdgeQueueCache.Enqueue(cb);
        EnforceDelaunay();
        return true;
    }


    /// <summary>
    /// Splits an edge by inserting a vertex, creating new triangles on both sides (or one side if on boundary).
    /// </summary>
    /// <param name="sab">The sub-half-edge to split (from vertex a to b).</param>
    /// <param name="v">The vertex to insert on the edge.</param>
    /// <remarks>
    /// Creates the following topology:
    /// <code>
    ///  Before:          After:
    ///     c               c
    ///    / \             /|\
    ///   /   \           / | \
    ///  /     \         /  |  \
    /// a---+---b  =>   a---v---b
    ///  \     /         \  |  /
    ///   \   /           \ | /
    ///    \ /             \|/
    ///     d               d
    /// </code>
    /// Edge ab is split into av and vb. If both sides have triangles, both are split.
    /// If one side is exterior, only the interior triangle is split.
    /// </remarks>
    private void SplitHalfedge(SubHalfEdge sab, Vertex v)
    {
        var ab = sab.Parent;
        var abFace = sab.Face;
        var ba = ab.Twin;
        var sba = ba.FirstSub;
        var baFace = sba.Face;
        var sbc = sab.Next;
        var sca = sab.Prev;
        var b = ba.Origin;
        var c = sca.Parent.Origin;

        var vb = CreateHalfEdge(v, b);
        var svb = vb.FirstSub;
        var sbv = svb.Twin;
        var vc = CreateHalfEdge(v, c); // connects also v and c
        var svc = vc.FirstSub;
        var scv = svc.Twin;
        var sbaPrev = sba.Prev;

        // update triangle abc -> avc
        SetFace(abFace, sab, svc, sca);
        // new triangle vbc
        CreateFace(svb, sbc, scv);
        // update ba -> va
        ba.Origin = v;
        sba.Origin = v.SubVertex;

        _subHalfEdgeQueueCache.Clear();
        _subHalfEdgeSetCache.Clear();
        _subHalfEdgeSetCache.Add(sbc.Twin);
        _subHalfEdgeQueueCache.Enqueue(sbc.Twin);
        _subHalfEdgeSetCache.Add(sca.Twin);
        _subHalfEdgeQueueCache.Enqueue(sca.Twin);
        if (baFace == Exterior)
        {
            // update bv
            sbaPrev.Next = sbv;
            sbv.Prev = sbaPrev;
            sbv.Next = sba;
            sbv.Face = Exterior;
            sba.Prev = sbv;
        }
        else
        {
            var sad = sba.Next;
            var sdb = sbaPrev;
            var d = sdb.Parent.Origin;

            var vd = CreateHalfEdge(v, d); // connects also vId and d
            var svd = vd.FirstSub;
            var sdv = svd.Twin;
            // update triangle bad -> vad
            SetFace(baFace, sba, sad, sdv);
            // new triangle bvd
            CreateFace(sbv, svd, sdb); // sets anchor to sbv and face of sbv to bvd
            _subHalfEdgeSetCache.Add(sad.Twin);
            _subHalfEdgeQueueCache.Enqueue(sad.Twin);
            _subHalfEdgeSetCache.Add(sdb.Twin);
            _subHalfEdgeQueueCache.Enqueue(sdb.Twin);
        }
        EnforceDelaunay();
    }

    /// <summary>
    /// Splits a triangle by inserting a vertex at its interior, creating three new triangles.
    /// </summary>
    /// <param name="abc">The triangle face to split.</param>
    /// <param name="v">The vertex to insert inside the triangle.</param>
    /// <remarks>
    /// Creates the following topology:
    /// <code>
    ///         c
    ///        /*\
    ///       / * \
    ///      /  *  \
    ///     /   v   \
    ///    /  *   *  \
    ///   / *       * \
    ///  a-------------b
    /// </code>
    /// Triangle abcId is split into three triangles: abv, bcv, and cav.
    /// Three new half-edge pairs are created connecting vId to each corner.
    /// </remarks>
    private void SplitTriangle(Face abc, Vertex v)
    {
        // Extract triangle topology
        var sab = abc.Anchor;
        var sbc = sab.Next;
        var sca = sbc.Next;

        var a = sab.Parent.Origin;
        var b = sbc.Parent.Origin;
        var c = sca.Parent.Origin;

        var va = CreateHalfEdge(v, a);
        var sva = va.FirstSub;
        var sav = sva.Twin;
        var vb = CreateHalfEdge(v, b);
        var svb = vb.FirstSub;
        var sbv = svb.Twin;
        var vc = CreateHalfEdge(v, c);
        var svc = vc.FirstSub;
        var scv = svc.Twin;
        // update triangle abc -> abv
        SetFace(abc, sab, sbv, sva);
        // new triangle bcv
        CreateFace(sbc, scv, svb);
        // new triangle cav
        CreateFace(sca, sav, svc);

        _subHalfEdgeQueueCache.Clear();
        _subHalfEdgeSetCache.Clear();
        _subHalfEdgeSetCache.Add(sab.Twin);
        _subHalfEdgeQueueCache.Enqueue(sab.Twin);
        _subHalfEdgeSetCache.Add(sbc.Twin);
        _subHalfEdgeQueueCache.Enqueue(sbc.Twin);
        _subHalfEdgeSetCache.Add(sca.Twin);
        _subHalfEdgeQueueCache.Enqueue(sca.Twin);
        EnforceDelaunay();
    }


    #endregion

    #region Fixed Edge Preparation

    /// <summary>
    /// Attempts to prepare a constraint edge between two vertices by flipping crossing edges.
    /// This is the first phase of constraint insertion - it makes the edge path traversable
    /// by ensuring no non-constrained edges cross the segment.
    /// </summary>
    public bool TryConstraintSegment(Vertex source, Vertex target)
    {
        // Validate inputs
        if (source == target)
            return true;

        _halfEdgeListCache.Clear();
        _subHalfEdgeQueueCache.Clear();
        _subHalfEdgeSetCache.Clear();
        var src = source.Coordinate;
        var tgt = target.Coordinate;

        // Step 1: Walk from source to target, collecting transversal edges and marking collinear edges
        if (!GetTransversalsAndConstrainCollinear(src, tgt, source, target, out bool skippedConstraint))
            return false;
//#if DEBUG
//        WriteSvg("debug_constraint_inner.svg", []);
//#endif

        // Step 2: Flip non-constrained transversal edges to clear the path
        if (_halfEdgeListCache.Count > 0 && !TryClearSegmentPath(src, tgt))
                return false; // If we couldn't clear all transversals, the path is not traversable

        // Step 3: Mark newly collinear edges as constrained
        bool done = !skippedConstraint;
        foreach (var he in _halfEdgeListCache)
        {
            var heSrc = he.Source;
            var heTgt = he.Target;

            if (IsCollinearWith(src, tgt, heSrc, heTgt))
            {
                he.IsFixed = true;
            }
            else
            {
                done &= !OtherCrossesLine(src, tgt, heSrc, heTgt);
            }
        }

        EnforceDelaunay();

        return done;
    }

    private bool GetTransversalsAndConstrainCollinear(Vector128<long> src, Vector128<long> tgt,
        Vertex source, Vertex target, out bool skippedConstraint)
    {
        skippedConstraint = false;

        // Guard against infinite loops
        int guard = HalfEdges.Count;
        bool onVertex = true;
        var currRight = source.SubVertex.Incident.Parent;

        while (guard-- > 0)
        {
            if (onVertex)
            {
                // Follow collinear edge chain from current vertex
                while (RightIncident(source, src, tgt, out currRight))
                {
                    currRight.IsFixed = true;
                    source = currRight.Destination;

                    if (source == target)
                        return true;
                }
            }

            var dest = currRight.Destination;
            if (dest == target)
                return true;

            int sign = SideSign(dest, src, tgt);

            if (sign == 0)
            {
                // Destination is collinear
                if (onVertex)
                {
                    // mark edge only if origin was also collinear
                    currRight.IsFixed = true;
                }
                source = dest;

                if (source == target)
                    return true;

                onVertex = true;
                continue;
            }

            // Identify exit edge from current triangle
            var exitSide = sign > 0 ? currRight : currRight.Next;
            var entrySide = exitSide.Twin;

            // Stop if exterior boundary reached
            if (exitSide.FirstSub.Face == Exterior || entrySide.FirstSub.Face == Exterior)
                return _halfEdgeListCache.Count > 0;

            // Collect non-constrained transversal edge
            if (!(exitSide.IsFixed || entrySide.IsFixed))
            {
                _halfEdgeListCache.Add(entrySide);
            }
            else
            {
                skippedConstraint = true;
            }

            onVertex = false;
            currRight = entrySide.Next;
        }

        // Guard exceeded - topology corruption
        return guard < 0
            ? throw new InvalidOperationException(
                $"GetTransversals: Infinite loop detected (>{HalfEdges.Count} iterations) walking from " +
                $"{src} to {tgt}. This indicates corrupted mesh topology or degenerate geometry.")
            : _halfEdgeListCache.Count > 0;
    }

    private bool TryClearSegmentPath(Vector128<long> src, Vector128<long> tgt)
    {
        _halfEdgeQueueCache.Clear();
        // Reuse cached HashSet
        _halfEdgeSetCache.Clear();

        // Initialize queue
        foreach (var t in _halfEdgeListCache)
        {
            _halfEdgeQueueCache.Enqueue(t);
            _halfEdgeSetCache.Add(t);
        }

        int maxAttempts = _halfEdgeListCache.Count * _halfEdgeListCache.Count; // O(n²) safety limit
        int attemptCount = 0;

        System.Diagnostics.Debug.WriteLine($"TryClearSegmentPath start: list={_halfEdgeListCache.Count} queue={_halfEdgeQueueCache.Count}");
        while (_halfEdgeQueueCache.Count > 0 && attemptCount++ < maxAttempts)
        {    
            System.Diagnostics.Debug.WriteLine($"attempt {attemptCount}, queue before round={_halfEdgeQueueCache.Count}");
        
            int progress = 0;
            int roundCount = _halfEdgeQueueCache.Count;

            for (int i = 0; i < roundCount; i++)
            {
                var transversal = _halfEdgeQueueCache.Dequeue();
                _halfEdgeSetCache.Remove(transversal);

                var tSrc = transversal.Source;
                var tTgt = transversal.Target;

                // Skip if edge no longer crosses the segment
                if (!OtherCrossesLine(src, tgt, tSrc, tTgt))
                    continue;

                // Try to flip the edge
                if (FlipSide(transversal.FirstSub))
                {
                    tSrc = transversal.Source;
                    tTgt = transversal.Target;
                    progress++;

                    // Re-queue if still crossing
                    if (OtherCrossesLine(src, tgt, tSrc, tTgt) && _halfEdgeSetCache.Add(transversal))
                        _halfEdgeQueueCache.Enqueue(transversal);
                }
                else
                {
                    // Not flippable yet - re-queue for later attempt
                    if (_halfEdgeSetCache.Add(transversal))
                        _halfEdgeQueueCache.Enqueue(transversal);
                }
            }

            // Terminate if no progress made
            if (progress == 0)
                break;
        }
        if (_halfEdgeQueueCache.Count > 0)
        {
            System.Diagnostics.Debug.WriteLine("TryClearSegmentPath: Remaining edges:");
            foreach (var he in _halfEdgeQueueCache)
            {
                bool crosses = OtherCrossesLine(src, tgt, he.Source, he.Target);
                System.Diagnostics.Debug.WriteLine($"  he.Id={he.Id} crosses={crosses} fixed={he.IsFixed}");
            }
        }
        return _halfEdgeQueueCache.Count == 0;
    }

    #endregion

    #region Delaunay Flipping

    /// <summary>
    /// Attempts to flip an edge if it violates the Delaunay condition (when affected array is provided)
    /// or if the flip creates valid triangles (when affected is null, used during constraint preparation).
    /// </summary>
    /// <param name="sab">The sub-half-edge to potentially flip.</param>
    /// <returns><c>true</c> if the edge was flipped; <c>false</c> otherwise.</returns>
    /// <remarks>
    /// Flipping transforms a quadrilateral:
    /// <code>
    ///     c              c
    ///    / \            /|\
    ///   /   \          / | \
    ///  / abc \   =>   /  |  \
    /// a-------b      a   |   b
    ///  \ bad /        \  |  /
    ///   \   /          \ | /
    ///    \ /            \|/
    ///     d              d
    /// </code>
    /// Edge abId becomes cd. Cannot flip if:
    /// - Edge is constrained or on exterior boundary
    /// - All four vertices are not exact
    /// - Resulting triangles would be invalid (non-CCW)
    /// </remarks>
    private bool FlipSide(SubHalfEdge sab, bool delaunay = false)
    {
        var ab = sab.Parent;
        var abFace = sab.Face;
        var ba = ab.Twin;
        var sba = ba.FirstSub;
        var baFace = sba.Face;

        // Cannot flip assigned, exterior or splitted edges
        if (ab.IsFixed || ba.IsFixed
            || abFace == Exterior || baFace == Exterior
            || sab.Twin != sba)
            return false;
#if false
        WriteSvg($"before_flip.svg", []);
#endif

        // Extract quadrilateral topology
        var sbc = sab.Next;
        var sca = sab.Prev;
        var ca = sca.Parent;
        var sad = sba.Next;
        var sdb = sba.Prev;
        var db = sdb.Parent;

        var a = ab.Origin;
        var b = ba.Origin;
        var c = ca.Origin;
        var d = db.Origin;

        var pa = a.Coordinate;
        var pb = b.Coordinate;
        var pc = c.Coordinate;
        var pd = d.Coordinate;

        // Check validity: resulting triangles must be valid
        if (delaunay)
        {
            if (!pd.MustFlipDelaunay(pa, pb, pc))
                return false;
        }
        else
        {
            if (!(IsCCW(pc, pa, pd) && IsCCW(pd, pb, pc)))
                return false;
        }

        // Update vertex incidents
        var sa = a.SubVertex;
        var sb = b.SubVertex;
        var sc = c.SubVertex;
        var sd = d.SubVertex;
        sa.Incident = sad;
        sb.Incident = sbc;
        sc.Incident = sba;
        sd.Incident = sab;

        // Rebuild triangle DCA (left of dc, was abc)
        SetFace(abFace, sab, sca, sad);
        ab.Origin = d;
        sab.Origin = sd;

        // Rebuild triangle CDB (right of cd, was bad)
        SetFace(baFace, sba, sdb, sbc);
        ba.Origin = c;
        sba.Origin = sc;

        // Update affected edges for Delaunay enforcement
        if (_subHalfEdgeSetCache.Add(sab.Twin))
            _subHalfEdgeQueueCache.Enqueue(sab.Twin);
        if (_subHalfEdgeSetCache.Add(sca.Twin))
            _subHalfEdgeQueueCache.Enqueue(sca.Twin);
        if (_subHalfEdgeSetCache.Add(sad.Twin))
            _subHalfEdgeQueueCache.Enqueue(sad.Twin);
        if (_subHalfEdgeSetCache.Add(sdb.Twin))
            _subHalfEdgeQueueCache.Enqueue(sdb.Twin);
#if false
        WriteSvg($"after_flip.svg", []);
#endif

        return true;
    }

    public void EnforceDelaunay()
    {
        if (!IsTriangulation) return;
        while (_subHalfEdgeQueueCache.TryDequeue(out var he))
        {
            //_subHalfEdgeSetCache.Remove(he);
            FlipSide(he, true);
        }
    }

    #endregion

}

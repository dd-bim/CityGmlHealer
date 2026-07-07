using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlGeometry;

using System.Diagnostics;
using System.Runtime.CompilerServices;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;


public sealed partial class Partition
{
    /// <summary>
    /// Zweite, robuste Phase der Constraint-Einfügung (nach einem gescheiterten
    /// <see cref="TryConstraintSegment"/>): läuft von <paramref name="source"/> zu
    /// <paramref name="target"/> und erzeugt bei Bedarf echte neue <see cref="SubVertex"/>-
    /// Schnittpunkte (<see cref="SplitSubHalfEdge"/>) statt nur Kanten zu flippen. Mehrere
    /// aufeinanderfolgende Schnittpunkte auf demselben Dreieck werden gesammelt
    /// (<c>_subsegmentCache</c>) und beim Erreichen eines echten Vertex gemeinsam als
    /// mehrseitige Facet aufgetrennt (<see cref="SplitFacet"/>) — dadurch entsteht keine
    /// Dreiecks-, sondern eine allgemeine Polygon-Topologie (<see cref="IsTriangulation"/> wird <c>false</c>).
    /// </summary>
    public bool InsertConstraintSegment(Vertex source, Vertex target)
    {
        // This method is not thread-safe due to modifications to DCEL.
        // Trivial case: identical vertices
        if (source == target)
        {
            return false;
        }

        var src = source.Coordinate;
        var tgt = target.Coordinate;
        var subTarget = target.SubVertex;
        var current = source.SubVertex;
        int guard = SubHalfEdges.Count;
        var right = current.Incident;
        _subsegmentCache.Clear();

        while (current != subTarget && guard-- > 0)
        {
            // Step 1: Try to follow existing collinear edge chain
            if (current.Vertex is not null && RightIncident(current, src, tgt, out right))
            {
                //Debug.Assert(_subsegmentCache.Count == 0, "Subsegment cache should be empty when following existing collinear edges.");

                var straight = right.Parent;
                straight.IsFixed = true;

                var straightDest = straight.Destination;
                src = straightDest.Coordinate;
                current = straightDest.SubVertex;
                source = straightDest;
                continue;
            }

            var transversal = right.Next;

            // Step 2: Find the next crossing edge in the current face
            Fraction segmentPos, transversalPos, destPos = transversal.Twin.Position.Reverse();
            var transSrc = transversal.Source;
            var transTgt = transversal.Target;

            while (!Intersect(src, tgt, transSrc, transTgt, out segmentPos, out transversalPos)
                || transversalPos > destPos)
            {
                transversal = transversal.Next;
                transSrc = transversal.Source;
                transTgt = transversal.Target;
                destPos = transversal.Twin.Position.Reverse();
            }

            // Step 3: Handle intersection position
            if (!transversalPos.Equals(destPos))
            {
                var p = PointAt(transversalPos, transSrc, transTgt);
                var v = CreateSubVertex(p);
                _ = SplitSubHalfEdge(transversalPos, v, transversal);
                _subsegmentCache.Add((right, segmentPos, transversal));
                right = transversal.Twin;
                current = v;
                continue;
            }

            // Step 4: Split facet at transversal destination
            _subsegmentCache.Add((right, segmentPos, transversal));

            current = transversal.Destination;
            if (current.Vertex is not null)
            {
                var dest = current.Vertex!;
                var he = CreateHalfEdge(source, dest);
                he.IsFixed = true;
                var subSegment = he.FirstSub;
                // Calculate new positions if target != destId.
                Fraction newTarget = Fraction.NaN;
                if (dest != target)
                {
                    bool check = dest.Coordinate.PositionOf(src, tgt, out newTarget);
                    //Debug.Assert(check, "Failed to calculate the new position.");
                }
                foreach ((var a, Fraction bPos, var b) in _subsegmentCache)
                {
                    var pos = bPos;
                    if (!newTarget.IsNaN)
                    {
                        bool check = bPos.ScaleTo(newTarget, out pos);
                        //Debug.Assert(check, "Failed to scale position to new target.");
                    }
                    subSegment = SplitFacet(subSegment, a, pos, b);
                }
                _subsegmentCache.Clear();
                source = dest;
                src = dest.Coordinate;
            }
        }

        // Guard erschöpft, ohne subTarget zu erreichen (korrupte Topologie oder nicht
        // konvergierender Pfad): als Fehlschlag melden statt stillschweigend Erfolg zu melden.
        // SurfaceCheck.TryInner erwartet genau das (false -> SurfaceError.InvalidTopology).
        return current == subTarget;
    }


    /// <summary>
    /// Spaltet eine SubHalfEdge an einer exakten <see cref="Fraction"/>-Position in a→v/v→b auf,
    /// ohne die zugrunde liegende Ganzzahl-<see cref="HalfEdge"/> (<c>ab.Parent</c>) zu verändern —
    /// <paramref name="v"/> bleibt ein reiner <see cref="SubVertex"/> ohne eigenen Ganzzahl-Vertex.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SubHalfEdge SplitSubHalfEdge(Fraction position, SubVertex v, SubHalfEdge ab)
    {
        var ba = ab.Twin;
        var abNext = ab.Next;
        var baPrev = ba.Prev;
        var he = ab.Parent;
        var tw = he.Twin;
        var b = ba.Origin;
        var abFace = ab.Face;
        var baFace = ba.Face;
        var baPosition = ba.Position;

        var vb = CreateSubHalfEdge(v, position, b, baPosition, he);
        var bv = vb.Twin;

        // a->b becomes a->v->b (ab -> av)
        ab.Next = vb;
        vb.Prev = ab;
        if (abNext != null)
        {
            vb.Next = abNext;
            abNext.Prev = vb;
        }
        vb.Face = abFace;
        // b->a becomes b->v->a (ba -> vb)
        if (baPrev != null)
        {
            baPrev.Next = bv;
            bv.Prev = baPrev;
        }
        bv.Next = ba;
        ba.Prev = bv;
        ba.Origin = v;
        bv.Face = baFace;

        if (tw.FirstSub == ba)
            tw.FirstSub = bv;
        return vb;
    }


    /// <summary>
    /// Trennt die Facet zwischen <paramref name="start"/> und <paramref name="dest"/> entlang des
    /// neuen Constraint-<paramref name="segment"/>s auf: die alte Facet wird zur neuen
    /// (Dreiecks-)Face auf der einen Seite, die verbleibende (nun evtl. mehrseitige) Facet bleibt
    /// auf der anderen Seite bestehen. Setzt <see cref="IsTriangulation"/> auf <c>false</c>, da ab
    /// hier nicht mehr garantiert nur Dreiecke entstehen.
    /// </summary>
    private SubHalfEdge SplitFacet(SubHalfEdge segment, SubHalfEdge start, Fraction destPos, SubHalfEdge dest)
    {
        var b = dest.Destination;
        var startPrev = start.Prev;
        var baFace = start.Face;
        var destNext = dest.Next;

        IsTriangulation = false; // Splitting a facet creates a non-triangular face, so we can no longer guarantee triangulation

        var segmentNext = destPos.IsOne ? segment : SplitSubHalfEdge(destPos, b, segment);
        // Update next/prev
        startPrev.Next = segment;
        segment.Prev = startPrev;
        segment.Next = destNext;
        destNext.Prev = segment;

        // new Face assignment for the new segment
        CreateFace(segment);

        var segmentTwin = segment.Twin;
        dest.Next = segmentTwin;
        segmentTwin.Prev = dest;
        segmentTwin.Next = start;
        start.Prev = segmentTwin;
        segmentTwin.Face = baFace;

        baFace.Anchor = segmentTwin;


        return segmentNext;
    }



}

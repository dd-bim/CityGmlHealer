using CityGmlGeometry;
using CityGmlHealer.Mesh;
using System.Runtime.Intrinsics;
using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Healing;

public static partial class SurfaceMerge
{
    private const int NoBoundary = -1;
    private const int ExactMatchNormal = 0;
    private const int ExactMatchReversed = 1; // Häufigster Fall bei Holes!
    private const int InteriorInsideExterior = 2; // Kante liegt komplett drin
    private const int PartialOverlap = 3;

    public static int AbsorbTouchingInteriors(in Precision precision, SolidMesh mesh, HealingLog? log = null)
    {
        foreach (var block in mesh.Blocks)
        {
            if (block.InteriorBoundaryRingStarts.Count == 0) continue;
            foreach (var exteriorStart in block.ExteriorBoundaryRingStarts.ToArray())
            {
                foreach (HalfEdgeId interiorStart in block.InteriorBoundaryRingStarts.ToArray())
                {
                    if (!TryAbsorbInteriorRing(precision, mesh, block, exteriorStart, interiorStart, log)) continue;
                    return 1; // Erste gefundene Interior-Absorption sofort zurückgeben
                }
            }
        }
        return 0;
    }

    private static bool TryAbsorbInteriorRing(
    in Precision precision,
    SolidMesh mesh,
    SurfaceBlock block,
    HalfEdgeId exteriorStart,
    HalfEdgeId interiorStart,
    HealingLog? log)
    {
        if (!Stitching.TryCollectFixedRing(mesh, block, exteriorStart, out var exterior)) return false;

        if (!Stitching.TryCollectFixedRing(mesh, block, interiorStart, out var interior)) return false;

        if (!TryFindSharedBoundary(
                precision,
                mesh,
                block,
                exterior,
                interior,
                out var extShared,
                out var intShared,
                out var overlapType))
        {
            return false;
        }

        if (!TryMergeBoundaryRings(precision, mesh, block,
                exterior,
                interior,
                extShared,
                intShared,
                overlapType,
                out var mergedStart))
        {
            return false;
        }

        return true;
    }

    private static bool TryFindSharedBoundary(in Precision precision, SolidMesh mesh, SurfaceBlock block, HalfEdgeId[] exterior, HalfEdgeId[] interior, out HalfEdgeId extShared, out HalfEdgeId intShared, out int overlapType)
    {
        extShared = HalfEdgeId.None;
        intShared = HalfEdgeId.None;
        overlapType = NoBoundary;
        var dropAxis = DominantAxis(block.Plane.Normal);
        foreach (var extEdge in exterior)
        {
            var extlocal2D = ToLocal2D([mesh.GetSearchPoint(mesh.OriginVertex(extEdge)), mesh.GetSearchPoint(mesh.DestVertex(extEdge))], double.Exp10(precision.Decimals), dropAxis);
            foreach (var intEdge in interior)
            {
                var intlocal2D = ToLocal2D([mesh.GetSearchPoint(mesh.OriginVertex(intEdge)), mesh.GetSearchPoint(mesh.DestVertex(intEdge))], double.Exp10(precision.Decimals), dropAxis);

                overlapType = AreEdgesSharingBoundary(
                    Vector128.Create(extlocal2D[0].U, extlocal2D[0].V),
                    Vector128.Create(extlocal2D[1].U, extlocal2D[1].V),
                    Vector128.Create(intlocal2D[0].U, intlocal2D[0].V),
                    Vector128.Create(intlocal2D[1].U, intlocal2D[1].V));
                if (overlapType > NoBoundary)
                {
                    extShared = extEdge;
                    intShared = intEdge;
                    return true; // Erste gefundene Kantenberührung sofort zurückgeben
                }
            }
        }
        return false;
    }

    private static int AreEdgesSharingBoundary(Vector128<long> e1, Vector128<long> e2, Vector128<long> i1, Vector128<long> i2)
    {
        // 1. Wenn sie nicht auf derselben unendlichen Geraden liegen -> sofort raus
        if (!IsCollinearWith(e1, i1, e2, i2)) return NoBoundary;

        // 2. Prüfung auf exakte Deckung (beide Richtungen)
        if (e1.Equals(i1) && e2.Equals(i2)) return ExactMatchNormal;
        if (e1.Equals(i2) && e2.Equals(i1)) return ExactMatchReversed; // <-- WICHTIG FÜR HOLES

        // 3. Prüfen, welche Punkte auf den Segmenten liegen
        bool i1OnE = IsPointOnSegment(e1, e2, i1);
        bool i2OnE = IsPointOnSegment(e1, e2, i2);
        bool e1OnI = IsPointOnSegment(i1, i2, e1);
        bool e2OnI = IsPointOnSegment(i1, i2, e2);

        // Fall A: Die Kante des Lochs liegt komplett innerhalb der Kante des Exteriors
        if (i1OnE && i2OnE) return InteriorInsideExterior;

        // Fall B: Teilweise Überlappungen (eine Ecke berührt, eine steht über)
        if (i1OnE || i2OnE || e1OnI || e2OnI)
        {
            return PartialOverlap;
        }

        return NoBoundary;
    }

    private static bool TryMergeBoundaryRings(
    in Precision precision,
    SolidMesh mesh,
    SurfaceBlock block,
    HalfEdgeId[] exterior,
    HalfEdgeId[] interior,
    HalfEdgeId extShared,
    HalfEdgeId intShared,
    int overlapType,
    out HalfEdgeId mergedStart)
    {
        mergedStart = HalfEdgeId.None;

        int extIdx = Array.IndexOf(exterior, extShared);
        int intIdx = Array.IndexOf(interior, intShared);

        var ext1 = mesh.OriginVertex(extShared);
        var ext2 = mesh.DestVertex(extShared);
        var int1 = mesh.OriginVertex(intShared);
        var int2 = mesh.DestVertex(intShared);

        var extMerged = new List<VertexId>();
        // Füge Edges vor dem Loch hinzu
        for (int i = 0; i <= extIdx; i++)
        {
            extMerged.Add(mesh.OriginVertex(exterior[i]));
        }
        //Partial / Inside:
        if (ext1 != int1)
        {
            extMerged.Add(int1);
        }
        // Füge Edges des Lochs hinzu
        for (int i = 1; i < interior.Length; i++)
        {
            var idx = (i + intIdx) % interior.Length;
            extMerged.Add(mesh.OriginVertex(interior[idx]));
        }

        //Partial / Inside:
        if (ext2 != int2)
        {
            mesh.InsertPoint(int2);
        }
        // Füge Edges vor dem Loch hinzu
        for (int i = extIdx + 1; i < exterior.Length; i++)
        {
            extMerged.Add(mesh.OriginVertex(exterior[i]));
        }
        var originals = new List<int>(exterior.Length);
        foreach (var vertex in extMerged)
        {
            originals.Add(mesh.GetOriginalPointIndex(block, vertex));
        }

        VertexRing mergedVertexRing = new VertexRing(extMerged.ToArray(), originals.ToArray());
        var mergedSurfaceRing = new SurfaceRingData(block.Plane, [new SurfacePolygonData(mergedVertexRing, [])], block.SurfaceType);

        var temporary = SurfaceBlockReplacementCommit.CreateTemporary(mesh, block);
        if (!SurfaceIngest.TryIngestOne(precision, mesh, temporary, mergedSurfaceRing))
        {
            return false;
        }
        SurfaceBlockReplacementCommit.Commit(mesh, new SurfaceBlockReplacement(block, temporary));
        mesh.Blocks.RemoveAt(temporary.Index);
        mesh.SetFixed(extShared, false);
        mesh.SetFixed(intShared, false);
        return true;
    }
}

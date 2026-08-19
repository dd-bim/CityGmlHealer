using CityGmlGeometry;
using CityGmlGeometry.Planes;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Vollständiger Topologie-Snapshot des Mesh (Dreiecke, Fixed/Deleted, Generated-Vertices,
/// Block-Buchhaltung) für transaktionale Heilungsschritte wie
/// <c>EmbeddedAppendageMerge</c>: bei Fehlschlag exakter Restore, kein halb mutierter Zustand.
/// </summary>
public sealed partial class SolidMesh
{
    internal sealed class TopologySnapshot
    {
        internal required int[] TriVerts;
        internal required int[] TriOpp;
        internal required int[] TriSurface;
        internal required BitSet FixedEdges;
        internal required BitSet DeletedTriangles;
        internal required Vector256<double>[] GeneratedPoints;
        internal required Vector256<double>[] ResolvedPointsCopy;
        internal required BitSet ResolvedVertices;
        internal required BlockSnap[] Blocks;
    }

    internal sealed class BlockSnap
    {
        internal required int ComponentId;
        internal required int Count;
        internal required bool FullyStitched;
        internal required TriangleId[] TriangleIndices;
        internal required HalfEdgeId[] BoundaryRingStarts;
        internal required HalfEdgeId[] ExteriorBoundaryRingStarts;
        internal required HalfEdgeId[] InteriorBoundaryRingStarts;
        internal required Dictionary<VertexId, PointIndex> OriginalPointOfVertex;
        internal required PlaneFitGroup[] PlaneFitGroups;
        internal required Plane Plane;
        internal required VertexId ExtrusionGroundVertexA;
        internal required VertexId ExtrusionGroundVertexB;
        internal required VertexId EavesRoofVertexA;
        internal required VertexId EavesRoofVertexB;
        internal required bool PlaneConstraintRelaxed;
        internal required bool ExportAsTriangles;
        internal required bool HoleFilledViaEarClip;
        internal required bool WallPlaneSplitException;
        internal required double WallPlaneSplitMaxResidual;
    }

    /// <summary>Erzeugt einen tiefen Snapshot der Mesh-Topologie (ohne Originalpunkte/VertexMap).</summary>
    internal TopologySnapshot CaptureTopologySnapshot()
    {
        var blockSnaps = new BlockSnap[Blocks.Count];
        for (int i = 0; i < Blocks.Count; i++)
        {
            var b = Blocks[i];
            blockSnaps[i] = new BlockSnap
            {
                ComponentId = b.ComponentId,
                Count = b.Count,
                FullyStitched = b.FullyStitched,
                TriangleIndices = [.. b.TriangleIndices],
                BoundaryRingStarts = [.. b.BoundaryRingStarts],
                ExteriorBoundaryRingStarts = [.. b.ExteriorBoundaryRingStarts],
                InteriorBoundaryRingStarts = [.. b.InteriorBoundaryRingStarts],
                OriginalPointOfVertex = new Dictionary<VertexId, PointIndex>(b.OriginalPointOfVertex),
                PlaneFitGroups = [.. b.PlaneFitGroups],
                Plane = b.Plane,
                ExtrusionGroundVertexA = b.ExtrusionGroundVertexA,
                ExtrusionGroundVertexB = b.ExtrusionGroundVertexB,
                EavesRoofVertexA = b.EavesRoofVertexA,
                EavesRoofVertexB = b.EavesRoofVertexB,
                PlaneConstraintRelaxed = b.PlaneConstraintRelaxed,
                ExportAsTriangles = b.ExportAsTriangles,
                HoleFilledViaEarClip = b.HoleFilledViaEarClip,
                WallPlaneSplitException = b.WallPlaneSplitException,
                WallPlaneSplitMaxResidual = b.WallPlaneSplitMaxResidual,
            };
        }

        var resolvedCopy = new Vector256<double>[_resolvedPoints.Length];
        if (_resolvedPoints.Length > 0)
            Array.Copy(_resolvedPoints, resolvedCopy, _resolvedPoints.Length);

        return new TopologySnapshot
        {
            TriVerts = [.. _triVerts],
            TriOpp = [.. _triOpp],
            TriSurface = [.. _triSurface],
            FixedEdges = _fixedEdges.Clone(),
            DeletedTriangles = _deletedTriangles.Clone(),
            GeneratedPoints = [.. _generatedPoints],
            ResolvedPointsCopy = resolvedCopy,
            ResolvedVertices = _resolvedVertices.Clone(),
            Blocks = blockSnaps,
        };
    }

    /// <summary>Stellt exakt den Zustand von <see cref="CaptureTopologySnapshot"/> wieder her.</summary>
    internal void RestoreTopologySnapshot(TopologySnapshot snap)
    {
        TruncateGeneratedVertices(0);
        _generatedPoints.AddRange(snap.GeneratedPoints);

        _triVerts.Clear();
        _triVerts.AddRange(snap.TriVerts);
        _triOpp.Clear();
        _triOpp.AddRange(snap.TriOpp);
        _triSurface.Clear();
        _triSurface.AddRange(snap.TriSurface);

        ReplaceBitSet(_fixedEdges, snap.FixedEdges);
        ReplaceBitSet(_deletedTriangles, snap.DeletedTriangles);
        ReplaceBitSet(_resolvedVertices, snap.ResolvedVertices);

        if (_resolvedPoints.Length < snap.ResolvedPointsCopy.Length)
            Array.Resize(ref _resolvedPoints, snap.ResolvedPointsCopy.Length);
        if (snap.ResolvedPointsCopy.Length > 0)
            Array.Copy(snap.ResolvedPointsCopy, _resolvedPoints, snap.ResolvedPointsCopy.Length);

        // HoleClosing / Merge / Wall-Split können NACH dem Snapshot neue SurfaceBlocks anhängen.
        // Ohne Truncation bleiben Waisen-Blöcke mit verwaisten TriangleIndices im Mesh und
        // erzeugen beim Export u. a. fixed-ring-invalid (DDn-Regression nach Appendage-Merge).
        if (Blocks.Count > snap.Blocks.Length)
            Blocks.RemoveRange(snap.Blocks.Length, Blocks.Count - snap.Blocks.Length);

        int n = Math.Min(Blocks.Count, snap.Blocks.Length);
        for (int i = 0; i < n; i++)
        {
            var b = Blocks[i];
            var s = snap.Blocks[i];
            b.ComponentId = s.ComponentId;
            b.Count = s.Count;
            b.FullyStitched = s.FullyStitched;
            b.TriangleIndices.Clear();
            b.TriangleIndices.AddRange(s.TriangleIndices);
            b.BoundaryRingStarts.Clear();
            b.BoundaryRingStarts.AddRange(s.BoundaryRingStarts);
            b.ExteriorBoundaryRingStarts.Clear();
            b.ExteriorBoundaryRingStarts.AddRange(s.ExteriorBoundaryRingStarts);
            b.InteriorBoundaryRingStarts.Clear();
            b.InteriorBoundaryRingStarts.AddRange(s.InteriorBoundaryRingStarts);
            b.OriginalPointOfVertex.Clear();
            foreach (var kv in s.OriginalPointOfVertex)
                b.OriginalPointOfVertex[kv.Key] = kv.Value;
            b.PlaneFitGroups.Clear();
            b.PlaneFitGroups.AddRange(s.PlaneFitGroups);
            b.Plane = s.Plane;
            b.ExtrusionGroundVertexA = s.ExtrusionGroundVertexA;
            b.ExtrusionGroundVertexB = s.ExtrusionGroundVertexB;
            b.EavesRoofVertexA = s.EavesRoofVertexA;
            b.EavesRoofVertexB = s.EavesRoofVertexB;
            b.PlaneConstraintRelaxed = s.PlaneConstraintRelaxed;
            b.ExportAsTriangles = s.ExportAsTriangles;
            b.HoleFilledViaEarClip = s.HoleFilledViaEarClip;
            b.WallPlaneSplitException = s.WallPlaneSplitException;
            b.WallPlaneSplitMaxResidual = s.WallPlaneSplitMaxResidual;
        }
    }

    private static void ReplaceBitSet(BitSet target, BitSet source)
    {
        foreach (int i in target.ToArray())
            target.Unset(i);
        foreach (int i in source.ToArray())
            target.Set(i);
    }
}

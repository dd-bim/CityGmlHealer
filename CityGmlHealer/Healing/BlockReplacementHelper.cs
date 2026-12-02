using CityGmlHealer.Mesh;

namespace CityGmlHealer.Healing;

internal readonly record struct SurfaceBlockReplacement(
    SurfaceBlock Original,
    SurfaceBlock Temporary);

internal static class SurfaceBlockReplacementCommit
{
    internal static SurfaceBlock CreateTemporary(
        SolidMesh mesh,
        SurfaceBlock original)
    {
        var temporary = new SurfaceBlock
        {
            Index = new BlockId(mesh.Blocks.Count),
            SourceSurfaceIndex = original.SourceSurfaceIndex,
            SourceGeometryIndex = original.SourceGeometryIndex,
            SourcePosListIndex = original.SourcePosListIndex,
            SurfaceType = original.SurfaceType,
            Start = new TriangleId(mesh.TriangleCount),
            Plane = original.Plane,
            ComponentId = original.ComponentId,
        };
        temporary.PlaneFitGroups.AddRange(original.PlaneFitGroups);
        mesh.Blocks.Add(temporary);
        return temporary;
    }
    internal static void Commit(
        SolidMesh mesh,
        SurfaceBlockReplacement replacement)
    {
        var original = replacement.Original;
        var temporary = replacement.Temporary;

        foreach (var triangle in original.TriangleIndices.ToArray())
            mesh.DeleteTriangle(triangle);

        original.BoundaryRingStarts.Clear();
        original.ExteriorBoundaryRingStarts.Clear();
        original.InteriorBoundaryRingStarts.Clear();
        original.OriginalPointOfVertex.Clear();
        original.PlaneFitGroups.Clear();

        foreach (var triangle in temporary.TriangleIndices.ToArray())
            mesh.ReassignTriangleSurface(
                triangle,
                original.Index);

        original.BoundaryRingStarts.AddRange(
            temporary.BoundaryRingStarts);

        original.ExteriorBoundaryRingStarts.AddRange(
            temporary.ExteriorBoundaryRingStarts);

        original.InteriorBoundaryRingStarts.AddRange(
            temporary.InteriorBoundaryRingStarts);

        foreach (var item in temporary.OriginalPointOfVertex)
        {
            original.OriginalPointOfVertex.Add(
                item.Key,
                item.Value);
        }

        original.PlaneFitGroups.AddRange(
            temporary.PlaneFitGroups);

        original.Start = temporary.Start;
        original.Count = original.TriangleIndices.Count;
        original.FullyStitched = false;
    }
}
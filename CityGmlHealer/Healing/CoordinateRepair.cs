using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Plane2;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 8 (Ende): letzte Stelle, an der 3D-Punkte bewegt werden. Vertices, an denen mehrere Flächen
/// mit unterschiedlichen Ebenen zusammentreffen, werden per <see cref="Plane.TryIntersectTwo"/>
/// (genau 2 anliegende Flächen) bzw. <see cref="Plane.TryIntersectThree"/> (genau 3, oder eine daraus
/// ausgewählte Teilmenge bei ≥4) neu berechnet -- reine Operation auf <see cref="SolidMesh.Points"/>,
/// da alle beteiligten Flächen dieselbe Punktidentität teilen (kein Re-Mapping zwischen Strukturen
/// nötig, anders als im Vorgängerprojekt).
///
/// Übernimmt bewusst dieselbe Auswahl-/Toleranzlogik wie der Alt-Healer
/// (<c>CityGMLBuildingPartHealer.BuildingPartSolid.RecalculatePoints</c>/<c>TryRecalculateVertex</c>/
/// <c>TryProjectVertex</c>), adaptiert auf die neue <see cref="Plane"/>-/<see cref="SolidMesh"/>-API:
/// <list type="bullet">
/// <item>Die "anliegenden Flächen" eines Vertex werden -- anders als im Alt-Healer (dort über echte
/// Cross-Surface-Halbkanten-Twins im <c>HalfEdgeMesh</c>) -- über die Randring-Mitgliedschaft
/// bestimmt (<see cref="Stitching.TryCollectFixedRing"/>): <see cref="SolidMesh"/> verknüpft Flächen
/// nie direkt per Twin (siehe <see cref="SolidMesh"/>-Typ-Doku), gemeinsame Vertex-Identität über
/// mehrere Randringe hinweg ist hier das einzige verlässliche Signal.</item>
/// <item>2 anliegende Flächen -> <see cref="Plane.TryIntersectTwo"/>, 3 -> <see cref="Plane.TryIntersectThree"/>,
/// ≤1 -> unverändert.</item>
/// <item>≥4: kein gemeinsamer Schnittpunkt aller Ebenen möglich. "Unverzichtbare" Flächen (weder
/// dreieckig noch <see cref="SurfaceType.Roof"/> noch <see cref="SurfaceType.None"/> -- Letzteres ist
/// eine im Alt-Healer nicht existente, hier aber ebenso verzichtbare Kategorie: synthetische
/// Lochschluss-Flächen aus <see cref="HoleClosing"/>) müssen in der gewählten 3er-Kombination
/// enthalten sein. Bei mehr als 3 unverzichtbaren Flächen ist der Vertex nicht sauber heilbar -- bleibt
/// unverändert. Sonst werden alle 3er-Teilmengen der anliegenden Flächen nach einer flächen- und
/// winkelgewichteten Qualität (<c>ComputeIntersectionQuality</c>-Analogon) sortiert, die erste
/// Kombination, die alle unverzichtbaren Flächen abdeckt, gewinnt.</item>
/// <item>Toleranzstaffelung wie im Original: Abweichung neu-/alt-Punkt &gt; 2×/3× (2-/3-Ebenen-Fall)
/// <see cref="Precision.PointThresholdSquared"/> -> Kombination verwerfen (Indiz für grob
/// fehlerhafte Eingabegeometrie); Abweichung &lt;= <see cref="Precision.DecimalsThresholdSquared"/>
/// -> Punkt trotz Erfolg NICHT überschreiben (vermeidet Rauschen unterhalb der Rundungsauflösung).</item>
/// </list>
/// Anders als im Alt-Healer bricht ein nicht heilbarer Vertex NICHT die gesamte Healing ab (der
/// Aufrufer <see cref="Healer.TryHeal"/> behandelt diese Phase als reines Best-Effort-Finish) -- ein
/// unveränderter Punkt an einer seltenen, nicht eindeutig auflösbaren Ecke ist unkritisch.
/// </summary>
public static class CoordinateRepair
{
    public static void RecalculateMultiPlanePoints(in Precision precision, SolidMesh mesh)
    {
        var incidentBlocks = CollectIncidentBlocks(mesh);
        var areaCache = new Dictionary<int, double>();

        foreach (var (vertex, blockIndices) in incidentBlocks)
        {
            if (blockIndices.Count < 2)
                continue;

            TryRecalculateVertex(in precision, mesh, vertex, blockIndices, areaCache);
        }
    }

    /// <summary>
    /// Anliegende Flächen je Vertex über die Randring-Mitgliedschaft ALLER Blöcke bestimmen (siehe
    /// Typ-Doku) -- ein Vertex, der in KEINEM Randring auftaucht (reiner Interieur-Punkt einer
    /// Triangulation), hat keinen Eintrag und wird nie angefasst.
    /// </summary>
    private static Dictionary<int, List<int>> CollectIncidentBlocks(SolidMesh mesh)
    {
        var result = new Dictionary<int, List<int>>();

        void Add(int vertex, int blockIndex)
        {
            if (!result.TryGetValue(vertex, out var list))
                result[vertex] = list = [];
            if (!list.Contains(blockIndex))
                list.Add(blockIndex);
        }

        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;

            foreach (int start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring))
                    continue;
                foreach (int he in ring)
                    Add(mesh.OriginVertex(he), block.Index);
            }
        }

        return result;
    }

    private static void TryRecalculateVertex(
        in Precision precision, SolidMesh mesh, int vertex, List<int> blockIndices, Dictionary<int, double> areaCache)
    {
        if (blockIndices.Count == 2)
        {
            TryProjectVertex(in precision, mesh, vertex, mesh.Blocks[blockIndices[0]].Plane, mesh.Blocks[blockIndices[1]].Plane);
            return;
        }

        if (blockIndices.Count == 3)
        {
            TryProjectVertex(in precision, mesh, vertex,
                mesh.Blocks[blockIndices[0]].Plane, mesh.Blocks[blockIndices[1]].Plane, mesh.Blocks[blockIndices[2]].Plane);
            return;
        }

        // >= 4 anliegende Flaechen: kein gemeinsamer Schnittpunkt aller Ebenen moeglich, siehe Typ-Doku.
        var candidates = new List<(int BlockIndex, Plane Plane, double Area)>(blockIndices.Count);
        foreach (int bi in blockIndices)
        {
            var block = mesh.Blocks[bi];
            if (!areaCache.TryGetValue(bi, out double area))
                areaCache[bi] = area = ComputeBlockArea(mesh, block);
            candidates.Add((bi, block.Plane, area));
        }

        var keep = new List<int>();
        for (int i = 0; i < candidates.Count; i++)
        {
            if (IsKeep(mesh, mesh.Blocks[candidates[i].BlockIndex]))
                keep.Add(i);
        }

        if (keep.Count > 3)
            return; // dieser Vertex ist mit den vorhandenen Flaechen nicht sauber heilbar -- unveraendert lassen.

        if (keep.Count == 3)
        {
            TryProjectVertex(in precision, mesh, vertex, candidates[keep[0]].Plane, candidates[keep[1]].Plane, candidates[keep[2]].Plane);
            return;
        }

        var combos = new List<(int a, int b, int c, double quality)>();
        for (int a = 0; a < candidates.Count; a++)
        for (int b = a + 1; b < candidates.Count; b++)
        for (int c = b + 1; c < candidates.Count; c++)
        {
            double w1 = candidates[a].Area, w2 = candidates[b].Area, w3 = candidates[c].Area;
            double minW = Math.Min(w1, Math.Min(w2, w3));
            double maxW = Math.Max(w1, Math.Max(w2, w3));
            if (maxW <= 0)
                continue;

            double wQuality = minW / maxW;
            var n1 = candidates[a].Plane.Normal;
            var n2 = candidates[b].Plane.Normal;
            var n3 = candidates[c].Plane.Normal;
            double aQuality = Math.Abs(Vector256.Dot(n1, n2.CrossProduct(n3)));
            combos.Add((a, b, c, aQuality * wQuality));
        }
        combos.Sort((x, y) => y.quality.CompareTo(x.quality));

        foreach (var (a, b, c, _) in combos)
        {
            int covered = 0;
            foreach (int k in keep)
            {
                if (k == a || k == b || k == c)
                    covered++;
            }
            if (covered < keep.Count)
                continue;

            if (TryProjectVertex(in precision, mesh, vertex, candidates[a].Plane, candidates[b].Plane, candidates[c].Plane))
                return;
        }
    }

    private static bool TryProjectVertex(in Precision precision, SolidMesh mesh, int vertex, in Plane planeA, in Plane planeB)
    {
        var current = mesh.Points[vertex];
        if (!Plane.TryIntersectTwo(in planeA, in planeB, current, out var adjusted))
        {
#if DEBUG
            HealerDiagnostics.CoordinateRepairFailed++;
#endif
            return false;
        }

        var delta = adjusted - current;
        double differenceSquared = Vector256.Dot(delta, delta);
        if (differenceSquared > 2 * precision.PointThresholdSquared)
        {
#if DEBUG
            HealerDiagnostics.CoordinateRepairFailed++;
#endif
            return false;
        }

        if (differenceSquared > precision.DecimalsThresholdSquared)
        {
            mesh.Points[vertex] = adjusted;
#if DEBUG
            HealerDiagnostics.CoordinateRepairApplied++;
#endif
        }
        return true;
    }

    private static bool TryProjectVertex(in Precision precision, SolidMesh mesh, int vertex, in Plane planeA, in Plane planeB, in Plane planeC)
    {
        var current = mesh.Points[vertex];
        if (!Plane.TryIntersectThree(in planeA, in planeB, in planeC, out var adjusted))
        {
#if DEBUG
            HealerDiagnostics.CoordinateRepairFailed++;
#endif
            return false;
        }

        var delta = adjusted - current;
        double differenceSquared = Vector256.Dot(delta, delta);
        if (differenceSquared > 3 * precision.PointThresholdSquared)
        {
#if DEBUG
            HealerDiagnostics.CoordinateRepairFailed++;
#endif
            return false;
        }

        if (differenceSquared > precision.DecimalsThresholdSquared)
        {
            mesh.Points[vertex] = adjusted;
#if DEBUG
            HealerDiagnostics.CoordinateRepairApplied++;
#endif
        }
        return true;
    }

    /// <summary>Unverzichtbar (analog Alt-Healer): weder dreieckiger Außenring noch Dach noch synthetische Lochschluss-Fläche.</summary>
    private static bool IsKeep(SolidMesh mesh, SurfaceBlock block)
        => block.SurfaceType != SurfaceType.Roof
            && block.SurfaceType != SurfaceType.None
            && !IsTriangleOuterRing(mesh, block);

    private static bool IsTriangleOuterRing(SolidMesh mesh, SurfaceBlock block)
    {
        if (block.BoundaryRingStarts.Count == 0)
            return false;
        return Stitching.TryCollectFixedRing(mesh, block, block.BoundaryRingStarts[0], out var ring) && ring.Length == 3;
    }

    private static double ComputeBlockArea(SolidMesh mesh, SurfaceBlock block)
    {
        double area = 0;
        foreach (int t in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(t))
                continue;

            int baseE = t * 3;
            var a = mesh.Points[mesh.TriVerts[baseE]];
            var b = mesh.Points[mesh.TriVerts[baseE + 1]];
            var c = mesh.Points[mesh.TriVerts[baseE + 2]];
            var cross = (b - a).CrossProduct(c - a);
            area += 0.5 * Math.Sqrt(Vector256.Dot(cross, cross));
        }
        return area;
    }
}

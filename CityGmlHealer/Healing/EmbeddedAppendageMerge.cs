using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase nach <see cref="CoordinateRepair"/>: heilt das Muster <c>embedded-appendage</c>
/// (Schornstein/Turm vom Erdgeschoss modelliert, Grundriss im Träger, gleiche Sockelhöhe).
///
/// <list type="bullet">
/// <item><b>Träger = größtes Solid</b> (AABB-Volumen, dann Footprint-Fläche).</item>
/// <item><b>Unterfall B</b> (Anbau-Solid liegt <em>volumetrisch vollständig</em> im Träger):
///   Solid komplett entfernen (Heilung <c>RE_B_EMBEDDED_APPENDAGE_REMOVED</c>).
///   Nicht: „nur unter dem Dach“ — nur echte Volumen-Containment.</item>
/// <item><b>Unterfall A</b> (durchstößt Dach): Anbau unter Dachhöhe kappen, Loch ins Trägerdach,
///   Naht an der Schnittkante, eine <see cref="SurfaceBlock.ComponentId"/>
///   (<c>RE_B_EMBEDDED_APPENDAGE_MERGED</c>).</item>
/// </list>
/// Fail-soft je Paar (kein Alles-oder-nichts): bei unklaren Gates oder Mesh-Fehlschlag Rollback
/// und unverändertes Overlap später in SolidValidation.
/// </summary>
internal static class EmbeddedAppendageMerge
{
    public static int TryMergeAll(in Precision precision, SolidMesh mesh, HealingLog? log)
    {
        var components = CollectComponents(mesh);
        if (components.Count < 2)
            return 0;

        // Größtes zuerst als potenzielle Träger; Paare (carrier, appendage) mit carrier größer.
        components.Sort(static (a, b) =>
        {
            int c = b.Volume.CompareTo(a.Volume);
            return c != 0 ? c : b.FootprintArea.CompareTo(a.FootprintArea);
        });

        int actions = 0;
        // Nach Löschen/Merge Component-IDs ändern sich — jeweils frisch sammeln.
        for (int guard = 0; guard < 16; guard++)
        {
            components = CollectComponents(mesh);
            if (components.Count < 2)
                break;
            components.Sort(static (a, b) =>
            {
                int c = b.Volume.CompareTo(a.Volume);
                return c != 0 ? c : b.FootprintArea.CompareTo(a.FootprintArea);
            });

            bool did = false;
            for (int ci = 0; ci < components.Count && !did; ci++)
            {
                for (int aj = 0; aj < components.Count; aj++)
                {
                    if (ci == aj)
                        continue;
                    // Carrier muss strikt größer sein.
                    if (components[ci].Volume < components[aj].Volume - 1e-9)
                        continue;
                    if (components[ci].Volume <= components[aj].Volume + 1e-9
                        && components[ci].FootprintArea <= components[aj].FootprintArea)
                        continue;

                    if (!TryProcessPair(in precision, mesh, components[ci], components[aj], log))
                        continue;
                    actions++;
                    did = true;
                    break;
                }
            }
            if (!did)
                break;
        }
        return actions;
    }

    private static bool TryProcessPair(
        in Precision precision,
        SolidMesh mesh,
        ComponentInfo carrier,
        ComponentInfo appendage,
        HealingLog? log)
    {
        // Gate: gleiche Sockelhöhe.
        if (Math.Abs(carrier.MinZ - appendage.MinZ) > precision.PointThreshold)
            return false;

        // Gate: Footprint des Anbaus im Träger (AABB vorab, dann exakt 2D).
        if (!AabbFootprintContained(appendage, carrier))
            return false;
        if (appendage.FootprintRing.Length < 3 || carrier.FootprintRing.Length < 3)
            return false;
        if (!PolygonContainsPolygon(carrier.FootprintRing, appendage.FootprintRing))
            return false;

        // Dachstiche: vertikale Strahlen von Anbau-Footprint-Punkten gegen Träger-Roof.
        if (!TrySampleRoofCuts(in precision, mesh, carrier, appendage,
                out double cutZMin, out double cutZMax, out int hitCount)
            || hitCount == 0)
            return false;

        double cutZ = 0.5 * (cutZMin + cutZMax);
        bool piercing = appendage.MaxZ > cutZMax + precision.DecimalsThreshold;

        // Unterfall B: Solid liegt komplett im Träger-Volumen.
        // Kriterien (LOD2-prismen-tauglich, gemeinsame Bodenfläche erlaubt):
        //  - Footprint bereits im Träger (Gate oben)
        //  - AABB des Anbaus ⊆ AABB des Trägers
        //  - gesamtes Anbau-Volumen unter allen Dachstichen (MaxZ < cutZMin)
        // Nicht: „nur nicht durchstoßend“ (könnte seitlich/anders rausragen).
        if (!piercing)
        {
            if (!IsFullyInsideCarrierVolume(appendage, carrier, cutZMin, in precision))
                return false;
            var precB = precision;
            return TryCommitWithSnapshot(mesh, log, removed: true, precB, () =>
            {
                DeleteComponent(mesh, appendage.ComponentId);
                return true;
            });
        }

        // Unterfall A: Schnittlinie muss einigermaßen konstant sein.
        if (cutZMax - cutZMin > HealingTolerances.AppendageMaxCutHeightRange(in precision))
            return false;

        return TryMergePiercing(in precision, mesh, carrier, appendage, cutZ, log);
    }

    /// <summary>
    /// Snapshot → mutieren → Pre-Commit (Stitch/HoleClose + exportierbare Ringe) → Commit oder Restore.
    /// </summary>
    private static bool TryCommitWithSnapshot(
        SolidMesh mesh,
        HealingLog? log,
        bool removed,
        Precision precision,
        Func<bool> mutate)
    {
        var snap = mesh.CaptureTopologySnapshot();
        if (!mutate())
        {
            mesh.RestoreTopologySnapshot(snap);
            return false;
        }

        if (!PassesPreCommit(mesh, log, precision))
        {
            mesh.RestoreTopologySnapshot(snap);
            return false;
        }

        if (log is not null)
        {
            if (removed)
                log.EmbeddedAppendagesRemoved++;
            else
                log.EmbeddedAppendagesMerged++;
        }
        return true;
    }

    /// <summary>
    /// Commit nur wenn das Mesh wieder exportierbar und topologisch geschlossen ist.
    /// Einmal Stitch → optional HoleClosing → erneutes Stitch; Ring-Sammlung wie im Export
    /// (<see cref="Export.SurfaceExport"/>: Fixed-Rings bzw. Wall-Plane-Split-Zyklen).
    /// </summary>
    private static bool PassesPreCommit(SolidMesh mesh, HealingLog? log, Precision precision)
    {
        if (!Stitching.TryStitchAll(mesh, out var open, out _))
            return false;
        if (open.Count > 0)
        {
            // HoleClosing kann neue SurfaceBlocks anhängen — bei Fehlschlag stellt
            // RestoreTopologySnapshot die Block-Liste wieder auf Snapshot-Länge.
            _ = HoleClosing.TryCloseRemainingHoles(in precision, mesh, open, log);
            if (!Stitching.TryStitchAll(mesh, out open, out _) || open.Count > 0)
                return false;
        }

        foreach (var block in mesh.Blocks)
        {
            if (block.TriangleIndices.Count == 0)
                continue;

            bool anyReal = false;
            foreach (var t in block.TriangleIndices)
            {
                if (!mesh.IsGhostTriangle(t))
                {
                    anyReal = true;
                    break;
                }
            }
            if (!anyReal)
                return false;

            // Parität zu SurfaceExport.TryAddPolygonSurfaces:
            // WallPlaneSplit → alle Boundary-Zyklen; sonst Exterior+Interior Fixed-Rings.
            if (block.WallPlaneSplitException)
            {
                if (!Export.SurfaceExport.TryCollectAllSplitBoundaryVertexRings(mesh, block, out var rings)
                    || rings.Count == 0)
                    return false;
                continue;
            }

            if (block.ExteriorBoundaryRingStarts.Count == 0)
                return false;

            foreach (var start in block.ExteriorBoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring)
                    || ring.Length < 3)
                    return false;
            }
            foreach (var start in block.InteriorBoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring)
                    || ring.Length < 3)
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Volumen-Containment für Unterfall B: AABB im Träger und Anbau endet unter dem
    /// niedrigsten Dachstich (gesamter Körper unter der Dachhaut).
    /// </summary>
    private static bool IsFullyInsideCarrierVolume(
        ComponentInfo inner,
        ComponentInfo outer,
        double cutZMin,
        in Precision precision)
    {
        double slack = precision.DecimalsThreshold;
        // AABB inklusive gemeinsamer Flächen (Boden darf koplanar sein).
        if (inner.MinX < outer.MinX - slack || inner.MaxX > outer.MaxX + slack
            || inner.MinY < outer.MinY - slack || inner.MaxY > outer.MaxY + slack
            || inner.MinZ < outer.MinZ - slack || inner.MaxZ > outer.MaxZ + slack)
            return false;

        // Komplett unter der Dachhaut des Trägers an den Footprint-Proben.
        if (inner.MaxZ > cutZMin - precision.DecimalsThreshold)
            return false;

        return true;
    }

    private static bool TryMergePiercing(
        in Precision precision,
        SolidMesh mesh,
        ComponentInfo carrier,
        ComponentInfo appendage,
        double cutZ,
        HealingLog? log)
    {
        var appendageBlocks = BlocksOf(mesh, appendage.ComponentId);
        var carrierRoofBlocks = BlocksOf(mesh, carrier.ComponentId)
            .Where(static b => b.SurfaceType == SurfaceType.Roof && b.TriangleIndices.Count > 0)
            .ToList();
        if (carrierRoofBlocks.Count == 0 || appendageBlocks.Count == 0)
            return false;

        // `in`-Parameter darf nicht in Lambda — lokale Kopie.
        var prec = precision;
        double cut = cutZ;
        int carrierId = carrier.ComponentId;
        var footprint = appendage.FootprintRing;

        return TryCommitWithSnapshot(mesh, log, removed: false, prec, () =>
        {
            // Nur Geometrie mutieren — Stitch/HoleClose laufen ausschließlich in PassesPreCommit
            // (einmal, mit anschließender Ring-Validierung; kein doppeltes Flip-Risiko).
            foreach (var block in appendageBlocks)
            {
                if (block.SurfaceType != SurfaceType.Wall || block.TriangleIndices.Count == 0)
                    continue;
                if (!TryRebuildWallAboveCut(in prec, mesh, block, cut))
                    return false;
            }

            foreach (var block in appendageBlocks)
            {
                if (block.SurfaceType == SurfaceType.Ground)
                    ClearBlockTriangles(mesh, block);
            }

            if (!TryPunchRoofHole(in prec, mesh, carrierRoofBlocks, footprint, cut))
                return false;

            foreach (var block in appendageBlocks)
            {
                if (block.TriangleIndices.Count == 0)
                {
                    block.ComponentId = -1;
                    continue;
                }
                block.ComponentId = carrierId;
            }

            return true;
        });
    }

    /// <summary>
    /// Baut eine Wall oberhalb <paramref name="cutZ"/> neu: Footprint der bisherigen Wall-XY
    /// (aus Search/Final-Punkten) als Rechteck cutZ→maxZ, falls die Wall annähernd vertikal ist.
    /// </summary>
    private static bool TryRebuildWallAboveCut(
        in Precision precision, SolidMesh mesh, SurfaceBlock block, double cutZ)
    {
        var pts = CollectBlockFinalPoints(mesh, block);
        if (pts.Count < 3)
            return false;

        double maxZ = double.MinValue, minZ = double.MaxValue;
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            minZ = Math.Min(minZ, p[2]);
            maxZ = Math.Max(maxZ, p[2]);
            minX = Math.Min(minX, p[0]);
            maxX = Math.Max(maxX, p[0]);
            minY = Math.Min(minY, p[1]);
            maxY = Math.Max(maxY, p[1]);
        }
        if (maxZ <= cutZ + precision.DecimalsThreshold)
        {
            // Gesamte Wall unter Schnitt → entfernen.
            ClearBlockTriangles(mesh, block);
            return true;
        }
        if (minZ >= cutZ - precision.DecimalsThreshold)
            return true; // bereits komplett oberhalb

        // Vertikalitäts-Check: Wall-Ebene.
        if (block.Plane.Kind != PlaneKind.Vertical
            && Math.Abs(block.Plane.Normal[2]) > 0.2)
            return false;

        // Ring aus XY-Extrema der Wall (Bounding-Box der Wall in ihrer vertikalen Ebene).
        // Für axis-aligned LOD2-Wände: 4 Ecken bottom@cutZ + top@maxZ.
        var corners2d = DistinctXyCorners(pts);
        if (corners2d.Count < 2)
            return false;

        // Sortiere entlang längster horizontaler Richtung der Wall.
        var axis = block.Plane.AxisX;
        corners2d.Sort((a, b) =>
        {
            double da = a[0] * axis[0] + a[1] * axis[1];
            double db = b[0] * axis[0] + b[1] * axis[1];
            return da.CompareTo(db);
        });
        // Endpunkte der Wall-Fußlinie (extremal).
        var p0 = corners2d[0];
        var p1 = corners2d[^1];
        if (Math.Abs(p0[0] - p1[0]) + Math.Abs(p0[1] - p1[1]) < precision.DecimalsThreshold)
            return false;

        var v0b = AddResolvedVertex(mesh, Vector256.Create(p0[0], p0[1], cutZ, 0.0), in precision);
        var v1b = AddResolvedVertex(mesh, Vector256.Create(p1[0], p1[1], cutZ, 0.0), in precision);
        var v1t = AddResolvedVertex(mesh, Vector256.Create(p1[0], p1[1], maxZ, 0.0), in precision);
        var v0t = AddResolvedVertex(mesh, Vector256.Create(p0[0], p0[1], maxZ, 0.0), in precision);

        // Außenring CCW relativ zur Wall-Normalen (outward).
        VertexId[] verts = [v0b, v1b, v1t, v0t];
        int[] originals = [-1, -1, -1, -1];
        // Orientierung gegen Plane.Normal.
        var a = mesh.GetSearchPoint(v0b);
        var b = mesh.GetSearchPoint(v1b);
        var c = mesh.GetSearchPoint(v1t);
        var cross = (b - a).CrossProduct(c - a);
        if (Vector256.Dot(cross, block.Plane.Normal) < 0)
            (verts[1], verts[3]) = (verts[3], verts[1]);

        ClearBlockTriangles(mesh, block);
        var ring = new VertexRing(verts, originals);
        var data = new SurfaceRingData(block.Plane, [new SurfacePolygonData(ring, [])], SurfaceType.Wall);
        if (!SurfaceIngest.TryIngestOne(in precision, mesh, block, data))
            return false;
        block.Count = block.TriangleIndices.Count;
        // Alle neuen Vertices sind resolved; Ingest nutzt SearchPoints — sicherstellen.
        return true;
    }

    private static bool TryPunchRoofHole(
        in Precision precision,
        SolidMesh mesh,
        List<SurfaceBlock> roofBlocks,
        Vector128<double>[] footprintXy,
        double cutZ)
    {
        // Einfachster robuster Pfad: horizontales/quasi-horizontales Dach mit einem Block,
        // der den Footprint abdeckt. Mehrere Roof-Patches: den mit größter Überdeckung wählen.
        SurfaceBlock? best = null;
        double bestArea = -1;
        foreach (var roof in roofBlocks)
        {
            if (Math.Abs(roof.Plane.Normal[2]) < 0.5)
                continue; // zu steil für v1-Loch
            double area = Math.Abs(EstimateBlockArea(mesh, roof));
            if (area > bestArea)
            {
                bestArea = area;
                best = roof;
            }
        }
        if (best is null)
            return false;

        // Exterior-Ring des Dachs.
        if (best.ExteriorBoundaryRingStarts.Count != 1)
            return false;
        if (!Stitching.TryCollectFixedRing(mesh, best, best.ExteriorBoundaryRingStarts[0], out var exteriorEdges)
            || exteriorEdges.Length < 3)
            return false;

        var exteriorVerts = new VertexId[exteriorEdges.Length];
        var exteriorOrig = new int[exteriorEdges.Length];
        for (int i = 0; i < exteriorEdges.Length; i++)
        {
            exteriorVerts[i] = mesh.OriginVertex(exteriorEdges[i]);
            exteriorOrig[i] = mesh.GetOriginalPointIndex(best, exteriorVerts[i]).Value;
        }

        // Loch-Ring: Footprint-XY auf cutZ (bzw. Dachhöhe pro Punkt via Projektion auf Roof-Ebene).
        var holeVerts = new VertexId[footprintXy.Length];
        var holeOrig = new int[footprintXy.Length];
        for (int i = 0; i < footprintXy.Length; i++)
        {
            var xy = footprintXy[i];
            // Punkt auf Dach-Ebene: n·p = D, p=(x,y,z) → z aus Ebene wenn n_z != 0.
            double z = cutZ;
            var n = best.Plane.Normal;
            if (Math.Abs(n[2]) > 1e-9)
                z = (best.Plane.D - n[0] * xy[0] - n[1] * xy[1]) / n[2];
            holeVerts[i] = AddResolvedVertex(mesh, Vector256.Create(xy[0], xy[1], z, 0.0), in precision);
            holeOrig[i] = -1;
        }
        // Loch-Winding entgegengesetzt zum Außenring (in 2D).
        if (!EnsureHoleOppositeWinding(mesh, best.Plane, exteriorVerts, holeVerts))
            Array.Reverse(holeVerts);

        ClearBlockTriangles(mesh, best);
        var exterior = new VertexRing(exteriorVerts, exteriorOrig);
        var hole = new VertexRing(holeVerts, holeOrig);
        var data = new SurfaceRingData(
            best.Plane,
            [new SurfacePolygonData(exterior, [hole])],
            SurfaceType.Roof);
        if (!SurfaceIngest.TryIngestOne(in precision, mesh, best, data))
            return false;
        best.Count = best.TriangleIndices.Count;
        return true;
    }

    private static bool EnsureHoleOppositeWinding(
        SolidMesh mesh, Plane plane, VertexId[] exterior, VertexId[] hole)
    {
        double ext = SignedArea2D(mesh, plane, exterior);
        double hol = SignedArea2D(mesh, plane, hole);
        return ext * hol < 0;
    }

    private static double SignedArea2D(SolidMesh mesh, Plane plane, VertexId[] ring)
    {
        double a = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            var p = plane.ProjectToLocal(mesh.GetSearchPoint(ring[i]));
            var q = plane.ProjectToLocal(mesh.GetSearchPoint(ring[(i + 1) % ring.Length]));
            a += p[0] * q[1] - q[0] * p[1];
        }
        return a;
    }

    private static VertexId AddResolvedVertex(SolidMesh mesh, Vector256<double> point, in Precision precision)
    {
        double scale = double.Exp10(precision.Decimals);
        long kx = (long)Math.Round(point[0] * scale, MidpointRounding.ToEven);
        long ky = (long)Math.Round(point[1] * scale, MidpointRounding.ToEven);
        long kz = (long)Math.Round(point[2] * scale, MidpointRounding.ToEven);
        for (int vValue = 0; vValue < mesh.VertexCount; vValue++)
        {
            var v = new VertexId(vValue);
            var p = mesh.GetSearchPoint(v);
            long px = (long)Math.Round(p[0] * scale, MidpointRounding.ToEven);
            long py = (long)Math.Round(p[1] * scale, MidpointRounding.ToEven);
            long pz = (long)Math.Round(p[2] * scale, MidpointRounding.ToEven);
            if (px == kx && py == ky && pz == kz)
                return v;
        }
        var vertex = mesh.AddGeneratedVertex(point);
        mesh.SetResolvedPoint(vertex, point);
        return vertex;
    }

    private static void DeleteComponent(SolidMesh mesh, int componentId)
    {
        foreach (var block in mesh.Blocks)
        {
            if (block.ComponentId != componentId)
                continue;
            ClearBlockTriangles(mesh, block);
            block.ComponentId = -1;
        }
    }

    private static void ClearBlockTriangles(SolidMesh mesh, SurfaceBlock block)
    {
        foreach (var t in block.TriangleIndices.ToArray())
            mesh.DeleteTriangle(t);
        block.BoundaryRingStarts.Clear();
        block.ExteriorBoundaryRingStarts.Clear();
        block.InteriorBoundaryRingStarts.Clear();
        block.Count = 0;
    }

    private static List<SurfaceBlock> BlocksOf(SolidMesh mesh, int componentId)
    {
        var list = new List<SurfaceBlock>();
        foreach (var b in mesh.Blocks)
        {
            if (b.ComponentId == componentId && b.TriangleIndices.Count > 0)
                list.Add(b);
        }
        return list;
    }

    private readonly record struct ComponentInfo(
        int ComponentId,
        double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ,
        double Volume, double FootprintArea,
        Vector128<double>[] FootprintRing);

    private static List<ComponentInfo> CollectComponents(SolidMesh mesh)
    {
        var byId = new Dictionary<int, List<SurfaceBlock>>();
        foreach (var block in mesh.Blocks)
        {
            if (block.ComponentId < 0 || block.TriangleIndices.Count == 0)
                continue;
            if (!byId.TryGetValue(block.ComponentId, out var list))
                byId[block.ComponentId] = list = [];
            list.Add(block);
        }

        var result = new List<ComponentInfo>(byId.Count);
        foreach (var (id, blocks) in byId)
        {
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            double minZ = double.MaxValue, maxZ = double.MinValue;
            foreach (var block in blocks)
            {
                foreach (var p in CollectBlockFinalPoints(mesh, block))
                {
                    minX = Math.Min(minX, p[0]); maxX = Math.Max(maxX, p[0]);
                    minY = Math.Min(minY, p[1]); maxY = Math.Max(maxY, p[1]);
                    minZ = Math.Min(minZ, p[2]); maxZ = Math.Max(maxZ, p[2]);
                }
            }
            double dx = Math.Max(0, maxX - minX);
            double dy = Math.Max(0, maxY - minY);
            double dz = Math.Max(0, maxZ - minZ);
            double volume = dx * dy * dz;
            var footprint = TryBuildFootprintRing(mesh, blocks)
                ??
                [
                    Vector128.Create(minX, minY),
                    Vector128.Create(maxX, minY),
                    Vector128.Create(maxX, maxY),
                    Vector128.Create(minX, maxY),
                ];
            double area = Math.Abs(PolygonArea2D(footprint));
            result.Add(new ComponentInfo(id, minX, maxX, minY, maxY, minZ, maxZ, volume, area, footprint));
        }
        return result;
    }

    private static Vector128<double>[]? TryBuildFootprintRing(SolidMesh mesh, List<SurfaceBlock> blocks)
    {
        // Ground-Exterior bevorzugt.
        foreach (var block in blocks)
        {
            if (block.SurfaceType != SurfaceType.Ground || block.ExteriorBoundaryRingStarts.Count == 0)
                continue;
            if (!Stitching.TryCollectFixedRing(mesh, block, block.ExteriorBoundaryRingStarts[0], out var edges)
                || edges.Length < 3)
                continue;
            var ring = new Vector128<double>[edges.Length];
            for (int i = 0; i < edges.Length; i++)
            {
                var p = mesh.GetFinalPoint(block, mesh.OriginVertex(edges[i]));
                ring[i] = Vector128.Create(p[0], p[1]);
            }
            return ring;
        }
        return null;
    }

    private static List<Vector256<double>> CollectBlockFinalPoints(SolidMesh mesh, SurfaceBlock block)
    {
        var list = new List<Vector256<double>>();
        var seen = new BitSet(mesh.VertexCount);
        foreach (var t in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(t))
                continue;
            for (int c = 0; c < 3; c++)
            {
                var v = new VertexId(mesh.TriVerts[t.Edge(c)]);
                if (v == VertexId.Ghost || !seen.Add(v))
                    continue;
                list.Add(mesh.GetFinalPoint(block, v));
            }
        }
        return list;
    }

    private static List<Vector128<double>> DistinctXyCorners(List<Vector256<double>> pts)
    {
        var list = new List<Vector128<double>>();
        foreach (var p in pts)
        {
            var xy = Vector128.Create(p[0], p[1]);
            bool found = false;
            foreach (var q in list)
            {
                if (Math.Abs(q[0] - xy[0]) < 1e-6 && Math.Abs(q[1] - xy[1]) < 1e-6)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                list.Add(xy);
        }
        return list;
    }

    private static bool AabbFootprintContained(ComponentInfo inner, ComponentInfo outer)
        => inner.MinX >= outer.MinX - 1e-9 && inner.MaxX <= outer.MaxX + 1e-9
            && inner.MinY >= outer.MinY - 1e-9 && inner.MaxY <= outer.MaxY + 1e-9;

    private static bool PolygonContainsPolygon(Vector128<double>[] outer, Vector128<double>[] inner)
    {
        foreach (var p in inner)
        {
            if (!PointInPolygon(outer, p))
                return false;
        }
        return true;
    }

    private static bool PointInPolygon(Vector128<double>[] ring, Vector128<double> p)
    {
        // Ray-cast + boundary counts as inside.
        bool inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (PointOnSegment(a, b, p))
                return true;
            bool intersect = ((a[1] > p[1]) != (b[1] > p[1]))
                && (p[0] < (b[0] - a[0]) * (p[1] - a[1]) / (b[1] - a[1] + 1e-30) + a[0]);
            if (intersect)
                inside = !inside;
        }
        return inside;
    }

    private static bool PointOnSegment(Vector128<double> a, Vector128<double> b, Vector128<double> p)
    {
        double cross = (p[1] - a[1]) * (b[0] - a[0]) - (p[0] - a[0]) * (b[1] - a[1]);
        if (Math.Abs(cross) > 1e-8)
            return false;
        double dot = (p[0] - a[0]) * (b[0] - a[0]) + (p[1] - a[1]) * (b[1] - a[1]);
        if (dot < 0)
            return false;
        double len = (b[0] - a[0]) * (b[0] - a[0]) + (b[1] - a[1]) * (b[1] - a[1]);
        return dot <= len + 1e-8;
    }

    private static double PolygonArea2D(Vector128<double>[] ring)
    {
        double a = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            var p = ring[i];
            var q = ring[(i + 1) % ring.Length];
            a += p[0] * q[1] - q[0] * p[1];
        }
        return 0.5 * a;
    }

    private static double EstimateBlockArea(SolidMesh mesh, SurfaceBlock block)
    {
        double area = 0;
        foreach (var t in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(t))
                continue;
            var a = mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[t.Edge(0)]));
            var b = mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[t.Edge(1)]));
            var c = mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[t.Edge(2)]));
            var cross = (b - a).CrossProduct(c - a);
            area += 0.5 * Math.Sqrt(Vector256.Dot(cross, cross));
        }
        return area;
    }

    /// <summary>
    /// Vertikale Strahlen von Anbau-Footprint-Proben gegen Träger-Roof-Dreiecke.
    /// Liefert min/max getroffene Z.
    /// </summary>
    private static bool TrySampleRoofCuts(
        in Precision precision,
        SolidMesh mesh,
        ComponentInfo carrier,
        ComponentInfo appendage,
        out double cutZMin,
        out double cutZMax,
        out int hitCount)
    {
        cutZMin = double.MaxValue;
        cutZMax = double.MinValue;
        hitCount = 0;
        var roofTris = new List<(Vector256<double> A, Vector256<double> B, Vector256<double> C)>();
        foreach (var block in BlocksOf(mesh, carrier.ComponentId))
        {
            if (block.SurfaceType != SurfaceType.Roof)
                continue;
            foreach (var t in block.TriangleIndices)
            {
                if (mesh.IsGhostTriangle(t))
                    continue;
                roofTris.Add((
                    mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[t.Edge(0)])),
                    mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[t.Edge(1)])),
                    mesh.GetFinalPoint(block, new VertexId(mesh.TriVerts[t.Edge(2)]))));
            }
        }
        if (roofTris.Count == 0)
            return false;

        // Proben: Footprint-Vertices + Mittelpunkt.
        var samples = new List<Vector128<double>>(appendage.FootprintRing);
        double cx = 0, cy = 0;
        foreach (var p in appendage.FootprintRing)
        {
            cx += p[0];
            cy += p[1];
        }
        cx /= appendage.FootprintRing.Length;
        cy /= appendage.FootprintRing.Length;
        samples.Add(Vector128.Create(cx, cy));

        foreach (var s in samples)
        {
            if (!TryRayHitRoofZ(s[0], s[1], roofTris, out double z))
                continue;
            hitCount++;
            cutZMin = Math.Min(cutZMin, z);
            cutZMax = Math.Max(cutZMax, z);
        }
        return hitCount == samples.Count; // ALLE Proben müssen Treffer haben, sonst ist der BuildingPart nicht vollständig unter dem Dach (Fall B), bzw. durchstößt nicht vollständig das Dach (Fall A). Siehe issue #8
    }

    private static bool TryRayHitRoofZ(
        double x, double y,
        List<(Vector256<double> A, Vector256<double> B, Vector256<double> C)> tris,
        out double zHit)
    {
        zHit = double.NaN;
        double bestZ = double.MinValue;
        bool any = false;
        foreach (var (a, b, c) in tris)
        {
            // Möller–Trumbore für Strahl (x,y,-∞)→+Z, oder baryzentrisch in XY.
            if (!BarycentricXy(a, b, c, x, y, out double u, out double v, out double w))
                continue;
            double z = u * a[2] + v * b[2] + w * c[2];
            if (!any || z > bestZ)
            {
                bestZ = z;
                any = true;
            }
        }
        if (!any)
            return false;
        zHit = bestZ;
        return true;
    }

    private static bool BarycentricXy(
        Vector256<double> a, Vector256<double> b, Vector256<double> c,
        double x, double y, out double u, out double v, out double w)
    {
        double v0x = b[0] - a[0], v0y = b[1] - a[1];
        double v1x = c[0] - a[0], v1y = c[1] - a[1];
        double v2x = x - a[0], v2y = y - a[1];
        double den = v0x * v1y - v1x * v0y;
        if (Math.Abs(den) < 1e-18)
        {
            u = v = w = 0;
            return false;
        }
        double inv = 1.0 / den;
        v = (v2x * v1y - v1x * v2y) * inv;
        w = (v0x * v2y - v2x * v0y) * inv;
        u = 1.0 - v - w;
        const double eps = -1e-9;
        return u >= eps && v >= eps && w >= eps;
    }
}

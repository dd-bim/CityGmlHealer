using CityGmlElements;
using CityGmlGeometry;
using CityGmlHealer;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace Analyzer;

/// <summary>
/// Manuelles Diagnosewerkzeug: heilt gezielte Buildings (per <c>gml:id</c>) aus einer GML-Datei und
/// gibt detaillierte Zwischenschritte aus. Aufruf: <c>dotnet run --project Analyzer -- ID1 ID2 ...</c>.
/// Env-Variablen: <c>GML_PATH</c> (Default <c>TestFehler.gml</c>, der kuratierte Analyse-Datensatz,
/// siehe CLAUDE.md), <c>SURFACE_INFO=idx1,idx2,...</c> (Block-Metadaten dumpen),
/// <c>DEEP=1</c> (<see cref="Investigate"/>, inkl. <c>PROBE_EDGE=&lt;halfEdge&gt;</c> für einen
/// gezielten Twin-Check direkt nach <c>SurfaceIngest</c>), <c>STACK_TRACE=1</c>
/// (<see cref="RunWithStackTrace"/>), <c>RING_DUMP=block,start</c>
/// (<see cref="DumpRingAfterFullPipeline"/>), <c>TRIANGLE_DUMP=block,triangle</c>
/// (<see cref="DumpTriangleAfterFullPipeline"/>). Die Diagnosewerkzeuge außer dem initialen
/// <see cref="Healer.Heal"/>-Aufruf arbeiten weiterhin pro EINZELNEM BuildingPart (siehe Kommentar in
/// <see cref="Main"/>), nicht Building-weit.
/// </summary>
internal class Program
{
    static void Main(string[] args)
    {
        string gmlPath = Environment.GetEnvironmentVariable("GML_PATH")
            ?? @"E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestFehler\TestFehler.gml";
        // Defaults decken sich bewusst mit citygml2sqlite (siehe dessen ParseArguments): abweichende
        // Toleranzen wuerden denselben Fall anders heilen als der tatsaechliche Produktionslauf.
        // Optional: POINT_THRESHOLD / PLANE_THRESHOLD / DECIMALS (z. B. TestKlein-Benchmark 0.05/0.02).
        int decimals = int.TryParse(Environment.GetEnvironmentVariable("DECIMALS"), out var d) ? d : 3;
        double pointThr = double.TryParse(Environment.GetEnvironmentVariable("POINT_THRESHOLD"),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var pt) ? pt : 0.001;
        double planeThr = double.TryParse(Environment.GetEnvironmentVariable("PLANE_THRESHOLD"),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var pl) ? pl : 0.001;
        var precision = new Precision(decimals, pointThr, planeThr);
        Console.WriteLine($"Precision: decimals={decimals} point={pointThr} plane={planeThr}");

        if (args.Length == 0)
        {
            Console.WriteLine("Usage: dotnet run --project Analyzer -- <gml:id> [<gml:id> ...]");
            Console.WriteLine($"  (GML_PATH={gmlPath})");
            return;
        }
        string[] targetIds = args;

        // Leer = kein Funktionsfilter (siehe citygml2sqlite-Default) -- ein hartcodierter Filter würde
        // Buildings mit anderen Funktionscodes stillschweigend übergehen, obwohl die Produktion
        // (ohne --functions) sie mit heilt.
        if (!ReadCityGml.TryOpenCityGmlFile(in precision, gmlPath, [],
            out var reader, out var readFailure))
        {
            Console.WriteLine($"Open failed: {readFailure.Log}");
            return;
        }

        using (reader)
        {
            while (reader.TryReadNext(out var building))
            {
                if (!targetIds.Contains(building.GmlId))
                    continue;

                Console.WriteLine($"Building: {building.GmlId}");

                // Reproduziert das ECHTE Produktionsverhalten (Building-weite Heilung, EIN
                // Healer.Heal-Aufruf fuer ALLE BuildingParts zusammen) -- ein einzelner Aufruf pro
                // Building, nicht mehr pro Teil.
                {
                    var result = Healer.Heal(in precision, building);
                    Console.WriteLine($"  FullHeal (Building-weit): Succeeded={result.Succeeded} phase={result.FailedPhase}");
                    foreach (var iss in result.Issues)
                        Console.WriteLine($"    Issue: {iss.Code} {string.Join(",", iss.Parameters.Select(p => $"{p.Name}={p.Value}"))}");
                }

                // Die folgenden Diagnosewerkzeuge arbeiten weiterhin pro EINZELNEM Teil (als eigenes
                // Ein-Teil-Building gewrappt) -- nuetzlich fuer tiefe Analyse EINER Flaeche/EINES
                // Blocks, aber KEINE vollstaendige Reproduktion der Building-weiten Heilung oben.
                foreach (var part in building.BuildingParts)
                {
                    var singlePartBuilding = CityGmlElements.Elements.Building.FromSingleBuildingPart(part);
                    if (Environment.GetEnvironmentVariable("SURFACE_INFO") is { } surfSpec)
                    {
                        var mesh = new SolidMesh(part.Points, part.Anchor);
                        if (InitialGeometry.TryPrepare(in precision, singlePartBuilding, mesh, out var r0)
                            && SurfaceIngest.TryIngestAll(in precision, mesh, singlePartBuilding, r0))
                        {
                            foreach (var idxStr in surfSpec.Split(','))
                            {
                                int idx = int.Parse(idxStr);
                                if (idx < mesh.Blocks.Count)
                                {
                                    var b = mesh.Blocks[idx];
                                    Console.WriteLine($"    block={idx} SourceSurfaceIndex={b.SourceSurfaceIndex} " +
                                        $"GmlId={(b.SourceSurfaceIndex >= 0 ? part.Surfaces[b.SourceSurfaceIndex].GmlId : "n/a")} " +
                                        $"type={b.SurfaceType} planeNormal={b.Plane.Normal[0]:F3},{b.Plane.Normal[1]:F3},{b.Plane.Normal[2]:F3} " +
                                        $"triCount={b.TriangleIndices.Count}");
                                }
                            }
                        }
                    }
                    if (Environment.GetEnvironmentVariable("DEEP") == "1")
                        Investigate(in precision, part);
                    if (Environment.GetEnvironmentVariable("STACK_TRACE") == "1")
                        RunWithStackTrace(in precision, part);
                    if (Environment.GetEnvironmentVariable("RING_DUMP") is { } ringSpec)
                        DumpRingAfterFullPipeline(in precision, part, ringSpec);
                    if (Environment.GetEnvironmentVariable("TRIANGLE_DUMP") is { } triSpec)
                        DumpTriangleAfterFullPipeline(in precision, part, triSpec);
                }
            }
        }

        Console.WriteLine("done");
    }

    static void RunWithStackTrace(in Precision precision, CityGmlElements.Elements.BuildingPart part)
    {
        var building = CityGmlElements.Elements.Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);
        try
        {
            if (!InitialGeometry.TryPrepare(in precision, building, mesh, out var rings))
            {
                Console.WriteLine("  [ST] InitialGeometry failed");
                return;
            }
            if (!SurfaceIngest.TryIngestAll(in precision, mesh, building, rings))
            {
                Console.WriteLine("  [ST] SurfaceIngest failed");
                return;
            }
            List<int> openHalfEdges = [];
            for (int guard = 0; guard < 16; guard++)
            {
                if (!Stitching.TryStitchAll(mesh, out openHalfEdges))
                {
                    Console.WriteLine("  [ST] Stitching failed");
                    return;
                }
                if (!HoleClosing.TryAlignOpenBoundaries(in precision, mesh, openHalfEdges, out bool changed))
                {
                    Console.WriteLine("  [ST] BoundaryAlignment failed");
                    return;
                }
                if (!changed) break;
            }
            if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges))
            {
                Console.WriteLine("  [ST] HoleClosing failed");
                return;
            }
            if (openHalfEdges.Count > 0)
            {
                if (!Stitching.TryStitchAll(mesh, out var remaining))
                {
                    Console.WriteLine("  [ST] Restitching failed");
                    return;
                }
                if (remaining.Count != 0)
                {
                    Console.WriteLine("  [ST] open boundaries remain after restitch");
                    return;
                }
            }
            SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh);
            Console.WriteLine("  [ST] SurfaceMerge completed without exception");
            if (!CollinearCleanup.TrySimplifySolidEdges(in precision, mesh))
                Console.WriteLine("  [ST] CollinearCleanup returned false (no exception)");
            else
                Console.WriteLine("  [ST] CollinearCleanup completed without exception");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [ST] EXCEPTION: {ex.GetType().FullName}: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
        }
    }

    static void DumpRingAfterFullPipeline(in Precision precision, CityGmlElements.Elements.BuildingPart part, string ringSpec)
    {
        var parts = ringSpec.Split(',');
        int targetBlock = int.Parse(parts[0]);
        int targetStart = int.Parse(parts[1]);

        var building = CityGmlElements.Elements.Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);
        if (!InitialGeometry.TryPrepare(in precision, building, mesh, out var rings)) { Console.WriteLine("  [RD] InitialGeometry failed"); return; }
        if (!SurfaceIngest.TryIngestAll(in precision, mesh, building, rings)) { Console.WriteLine("  [RD] SurfaceIngest failed"); return; }
        List<int> openHalfEdges = [];
        for (int guard = 0; guard < 16; guard++)
        {
            if (!Stitching.TryStitchAll(mesh, out openHalfEdges)) { Console.WriteLine("  [RD] Stitching failed"); return; }
            if (!HoleClosing.TryAlignOpenBoundaries(in precision, mesh, openHalfEdges, out bool changed)) { Console.WriteLine("  [RD] BoundaryAlignment failed"); return; }
            if (!changed) break;
        }
        if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges)) { Console.WriteLine("  [RD] HoleClosing failed"); return; }
        if (openHalfEdges.Count > 0)
        {
            if (!Stitching.TryStitchAll(mesh, out var remaining)) { Console.WriteLine("  [RD] Restitching failed"); return; }
            if (remaining.Count != 0) { Console.WriteLine("  [RD] open boundaries remain"); return; }
        }
        SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh);
        if (!CollinearCleanup.TrySimplifySolidEdges(in precision, mesh)) { Console.WriteLine("  [RD] CollinearCleanup failed"); return; }

        if (targetBlock < mesh.Blocks.Count)
        {
            var blockPre = mesh.Blocks[targetBlock];
            if (Stitching.TryCollectFixedRing(mesh, blockPre, targetStart, out var preEdges))
            {
                Console.WriteLine("  [RD] PRE-repair positions:");
                foreach (int e in preEdges)
                {
                    int v = mesh.OriginVertex(e);
                    var sp = mesh.GetSearchPoint(v);
                    Console.WriteLine($"    vertex={v} point=({sp[0]:F6},{sp[1]:F6},{sp[2]:F6})");
                }
            }
        }

        if (!CoordinateRepair.TryRecalculateMultiPlanePoints(in precision, mesh)) { Console.WriteLine("  [RD] CoordinateRepair failed"); return; }

        if (targetBlock >= mesh.Blocks.Count) { Console.WriteLine($"  [RD] block {targetBlock} out of range ({mesh.Blocks.Count} blocks)"); return; }
        var block = mesh.Blocks[targetBlock];
        Console.WriteLine($"  [RD] block={targetBlock} type={block.SurfaceType} ExteriorStarts=[{string.Join(",", block.ExteriorBoundaryRingStarts)}] InteriorStarts=[{string.Join(",", block.InteriorBoundaryRingStarts)}]");
        if (!Stitching.TryCollectFixedRing(mesh, block, targetStart, out var halfEdges))
        {
            Console.WriteLine($"  [RD] TryCollectFixedRing failed for start={targetStart}");
            return;
        }
        var seen = new Dictionary<(double, double, double), List<int>>();
        for (int i = 0; i < halfEdges.Length; i++)
        {
            int vertex = mesh.OriginVertex(halfEdges[i]);
            var p = mesh.GetFinalPoint(block, vertex);
            var key = (Math.Round(p[0], 6), Math.Round(p[1], 6), Math.Round(p[2], 6));
            if (!seen.TryGetValue(key, out var list)) seen[key] = list = [];
            list.Add(i);
            Console.WriteLine($"    [{i}] vertex={vertex} point=({p[0]:F4},{p[1]:F4},{p[2]:F4})");
        }
        foreach (var (key, positions) in seen)
        {
            if (positions.Count <= 1) continue;
            Console.WriteLine($"    COLLISION at point {key}: ring positions [{string.Join(",", positions)}] vertices [{string.Join(",", positions.Select(pos => mesh.OriginVertex(halfEdges[pos])))}]");
            foreach (int pos in positions)
            {
                int v = mesh.OriginVertex(halfEdges[pos]);
                var sp = mesh.GetSearchPoint(v);
                int original = mesh.GetOriginalPointIndex(block, v);
                Console.WriteLine($"      vertex={v} pre-repair search point=({sp[0]:F6},{sp[1]:F6},{sp[2]:F6}) " +
                    $"generated={v >= mesh.VertexCount - mesh.GeneratedVertexCount} originalPointIndex={original}");
            }
        }
    }

    static void DumpTriangleAfterFullPipeline(in Precision precision, CityGmlElements.Elements.BuildingPart part, string triSpec)
    {
        var parts = triSpec.Split(',');
        int targetBlock = int.Parse(parts[0]);
        int targetTriangle = int.Parse(parts[1]);

        var building = CityGmlElements.Elements.Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);
        if (!InitialGeometry.TryPrepare(in precision, building, mesh, out var rings)) { Console.WriteLine("  [TD] InitialGeometry failed"); return; }
        if (!SurfaceIngest.TryIngestAll(in precision, mesh, building, rings)) { Console.WriteLine("  [TD] SurfaceIngest failed"); return; }
        List<int> openHalfEdges = [];
        for (int guard = 0; guard < 16; guard++)
        {
            if (!Stitching.TryStitchAll(mesh, out openHalfEdges)) { Console.WriteLine("  [TD] Stitching failed"); return; }
            if (!HoleClosing.TryAlignOpenBoundaries(in precision, mesh, openHalfEdges, out bool changed)) { Console.WriteLine("  [TD] BoundaryAlignment failed"); return; }
            if (!changed) break;
        }
        if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges)) { Console.WriteLine("  [TD] HoleClosing failed"); return; }
        if (openHalfEdges.Count > 0)
        {
            if (!Stitching.TryStitchAll(mesh, out var remaining)) { Console.WriteLine("  [TD] Restitching failed"); return; }
            if (remaining.Count != 0) { Console.WriteLine("  [TD] open boundaries remain"); return; }
        }
        SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh);
        if (!CollinearCleanup.TrySimplifySolidEdges(in precision, mesh)) { Console.WriteLine("  [TD] CollinearCleanup failed"); return; }

        var block = mesh.Blocks[targetBlock];
        int baseVertex = targetTriangle * 3;
        int av = mesh.TriVerts[baseVertex], bv = mesh.TriVerts[baseVertex + 1], cv = mesh.TriVerts[baseVertex + 2];
        Console.WriteLine($"  [TD] block={targetBlock} type={block.SurfaceType} triangle={targetTriangle} verts=({av},{bv},{cv}) ghost={mesh.IsGhostTriangle(targetTriangle)}");
        Console.WriteLine($"    PRE-repair: a={mesh.GetSearchPoint(av)} b={mesh.GetSearchPoint(bv)} c={mesh.GetSearchPoint(cv)}");

        if (!CoordinateRepair.TryRecalculateMultiPlanePoints(in precision, mesh)) { Console.WriteLine("  [TD] CoordinateRepair failed"); return; }
        var fa = mesh.GetFinalPoint(block, av);
        var fb = mesh.GetFinalPoint(block, bv);
        var fc = mesh.GetFinalPoint(block, cv);
        Console.WriteLine($"    POST-repair: a={fa} b={fb} c={fc}");
        var cross = (fb - fa).CrossProduct(fc - fa);
        Console.WriteLine($"    doubleAreaSquared={Vector256.Dot(cross, cross):E4} threshold={precision.DecimalsThresholdSquared * precision.DecimalsThresholdSquared:E4}");
    }

    static void Investigate(in Precision precision, CityGmlElements.Elements.BuildingPart part)
    {
        var building = CityGmlElements.Elements.Building.FromSingleBuildingPart(part);
        var mesh = new SolidMesh(part.Points, part.Anchor);

        if (!InitialGeometry.TryPrepare(in precision, building, mesh, out var rings))
        {
            Console.WriteLine("  InitialGeometry failed");
            return;
        }
        if (!SurfaceIngest.TryIngestAll(in precision, mesh, building, rings))
        {
            Console.WriteLine("  SurfaceIngest failed");
            return;
        }

        if (Environment.GetEnvironmentVariable("PROBE_EDGE") is { } probeSpec)
        {
            int probeEdge = int.Parse(probeSpec);
            int tri = SolidMesh.TriangleOf(probeEdge);
            Console.WriteLine($"  immediately after SurfaceIngest.TryIngestAll: Twin({probeEdge})={mesh.Twin(probeEdge)} " +
                $"(tri={SolidMesh.TriangleOf(mesh.Twin(probeEdge))} owner={mesh.TriSurface[SolidMesh.TriangleOf(mesh.Twin(probeEdge))]}) " +
                $"ownEdgeTri={tri} ownEdgeOwner={mesh.TriSurface[tri]}");
        }

        List<int> openHalfEdges = [];
        for (int guard = 0; guard < 16; guard++)
        {
            if (!Stitching.TryStitchAll(mesh, out openHalfEdges, out var stitchFailure))
            {
                Console.WriteLine($"  Stitching failed: reason={stitchFailure.Reason} block={stitchFailure.Block} edge={stitchFailure.Edge}");
                if (stitchFailure.Edge >= 0)
                {
                    int e = stitchFailure.Edge;
                    int tri = SolidMesh.TriangleOf(e);
                    Console.WriteLine($"    tri={tri} ghost={mesh.IsGhostTriangle(tri)} block={mesh.TriSurface[tri]} " +
                        $"a={mesh.OriginVertex(e)} b={mesh.DestVertex(e)} IsFixed={mesh.IsFixed(e)}");
                    DumpAllOwnersOfPair(mesh, mesh.OriginVertex(e), mesh.DestVertex(e));
                    DumpNearDuplicates(mesh, precision, mesh.OriginVertex(e));
                    DumpNearDuplicates(mesh, precision, mesh.DestVertex(e));
                }
                if (stitchFailure.Reason == "fixed-ring-invalid")
                {
                    DumpBlockRingStructure(mesh, mesh.Blocks[stitchFailure.Block]);
                    TraceRingWalk(mesh, mesh.Blocks[stitchFailure.Block], stitchFailure.Edge);
                    DumpIncidentTriangles(mesh, mesh.DestVertex(stitchFailure.Edge));
                }
                return;
            }
            Console.WriteLine($"  [guard={guard}] pre-align openHalfEdges={openHalfEdges.Count} blocks={mesh.Blocks.Count}");
            foreach (int e in openHalfEdges)
                Console.WriteLine($"    pre-align edge={e} IsFixed={mesh.IsFixed(e)} tri={SolidMesh.TriangleOf(e)} block={mesh.TriSurface[SolidMesh.TriangleOf(e)]} a={mesh.OriginVertex(e)} b={mesh.DestVertex(e)}");
            if (!HoleClosing.TryAlignOpenBoundaries(in precision, mesh, openHalfEdges, log: null, out bool changed, out var alignFailure))
            {
                Console.WriteLine($"  BoundaryAlignment failed: reason={alignFailure.Reason} block={alignFailure.Block} edge={alignFailure.Edge} vertex={alignFailure.Vertex}");
                return;
            }
            Console.WriteLine($"  [guard={guard}] changed={changed} blocksAfter={mesh.Blocks.Count}");
            foreach (int e in openHalfEdges)
                Console.WriteLine($"    post-align edge={e} IsFixed={mesh.IsFixed(e)}");
            if (!changed) break;
        }

        Console.WriteLine($"  openHalfEdges={openHalfEdges.Count}");
        foreach (int e in openHalfEdges)
        {
            int twin = mesh.Twin(e);
            int twinTri = SolidMesh.TriangleOf(twin);
            Console.WriteLine($"    edge={e} IsFixed(e)={mesh.IsFixed(e)} twin={twin} IsFixed(twin)={mesh.IsFixed(twin)} " +
                $"twinTri={twinTri} twinGhost={mesh.IsGhostTriangle(twinTri)} twinBlock={mesh.TriSurface[twinTri]} " +
                $"twinVerts=({mesh.TriVerts[twinTri*3]},{mesh.TriVerts[(twinTri*3)+1]},{mesh.TriVerts[(twinTri*3)+2]})");
        }
        var involvedVertices = new HashSet<int>();
        foreach (int e in openHalfEdges)
        {
            int a = mesh.OriginVertex(e), b = mesh.DestVertex(e);
            involvedVertices.Add(a);
            involvedVertices.Add(b);
            var pa = mesh.GetSearchPoint(a); var pb = mesh.GetSearchPoint(b);
            Console.WriteLine($"    edge={e} tri={SolidMesh.TriangleOf(e)} block={mesh.TriSurface[SolidMesh.TriangleOf(e)]} " +
                $"a={a}({pa[0]:F3},{pa[1]:F3},{pa[2]:F3}) b={b}({pb[0]:F3},{pb[1]:F3},{pb[2]:F3})");
        }

        // Fuer jeden beteiligten Vertex: alle Dreiecke, die ihn referenzieren, samt Fixed-Status
        // der ihm gegenueberliegenden/anliegenden Kanten -- zeigt den vollen lokalen Rand-Grad.
        foreach (int v in involvedVertices)
        {
            Console.WriteLine($"    vertex {v} incident triangles:");
            for (int t = 0; t < mesh.TriangleCount; t++)
            {
                if (mesh.DeletedTriangles.Contains(t)) continue;
                int b0 = t * 3;
                bool has = mesh.TriVerts[b0] == v || mesh.TriVerts[b0 + 1] == v || mesh.TriVerts[b0 + 2] == v;
                if (!has) continue;
                bool ghost = mesh.IsGhostTriangle(t);
                var verts = (mesh.TriVerts[b0], mesh.TriVerts[b0 + 1], mesh.TriVerts[b0 + 2]);
                int block = mesh.TriSurface[t];
                string fixedInfo = "";
                for (int c = 0; c < 3; c++)
                {
                    int he = b0 + c;
                    if (mesh.IsFixed(he))
                        fixedInfo += $" fixed({mesh.OriginVertex(he)}->{mesh.DestVertex(he)})";
                }
                Console.WriteLine($"      tri={t} block={block} ghost={ghost} verts={verts}{fixedInfo}");
            }
        }

        // Echte Owners-Map wie Stitching.TryStitchAll sie intern aufbaut: je Block jeden Ring ueber
        // TryCollectFixedRing ablaufen, nach ungeordnetem Vertex-Paar gruppieren.
        var owners = new Dictionary<(int a, int b), List<(int block, int edge)>>();
        foreach (var block in mesh.Blocks)
        {
            foreach (int start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring))
                {
                    Console.WriteLine($"    TryCollectFixedRing failed for block={block.Index} start={start}");
                    continue;
                }
                foreach (int he in ring)
                {
                    int a = mesh.OriginVertex(he), b = mesh.DestVertex(he);
                    var key = a < b ? (a, b) : (b, a);
                    if (!owners.TryGetValue(key, out var list))
                        owners[key] = list = [];
                    list.Add((block.Index, he));
                }
            }
        }
        foreach (int v in involvedVertices)
        {
            Console.WriteLine($"    vertex {v} owners-map entries:");
            foreach (var (key, list) in owners)
            {
                if (key.a != v && key.b != v) continue;
                var descr = string.Join(",", list.Select(o => $"block{o.block}:{mesh.OriginVertex(o.edge)}->{mesh.DestVertex(o.edge)}"));
                Console.WriteLine($"      pair=({key.a},{key.b}) owners={list.Count} [{descr}]");
            }
        }

        // Grobe Near-Duplicate-Suche unter allen tatsaechlich benutzten Vertices (nicht nur den
        // beteiligten) -- deckt auf, ob ein Steiner-/Snap-Artefakt einen Vertex nahe einem anderen
        // dupliziert hat.
        var used = new List<int>();
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            if (mesh.DeletedTriangles.Contains(t) || mesh.IsGhostTriangle(t)) continue;
            for (int c = 0; c < 3; c++) used.Add(mesh.TriVerts[(t * 3) + c]);
        }
        var distinctUsed = used.Distinct().ToList();
        for (int i = 0; i < distinctUsed.Count; i++)
        {
            for (int j = i + 1; j < distinctUsed.Count; j++)
            {
                int va = distinctUsed[i], vb = distinctUsed[j];
                var diff = mesh.GetSearchPoint(va) - mesh.GetSearchPoint(vb);
                double distSq = Vector256.Dot(diff, diff);
                if (distSq > 0 && distSq <= precision.PointThresholdSquared)
                    Console.WriteLine($"    NEAR-DUPLICATE: {va} and {vb} distance={Math.Sqrt(distSq):F4}");
            }
        }
    }

    static void DumpAllOwnersOfPair(SolidMesh mesh, int va, int vb)
    {
        Console.WriteLine($"    all owners of pair ({va},{vb}):");
        foreach (var block in mesh.Blocks)
        {
            foreach (int start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring))
                    continue;
                foreach (int he in ring)
                {
                    int a = mesh.OriginVertex(he), b = mesh.DestVertex(he);
                    if ((a == va && b == vb) || (a == vb && b == va))
                        Console.WriteLine($"      block={block.Index} type={block.SurfaceType} component={block.ComponentId} edge={he} dir={a}->{b}");
                }
            }
        }
    }

    static void DumpBlockRingStructure(SolidMesh mesh, SurfaceBlock block)
    {
        Console.WriteLine($"    block={block.Index} type={block.SurfaceType} " +
            $"BoundaryRingStarts=[{string.Join(",", block.BoundaryRingStarts)}] " +
            $"ExteriorStarts=[{string.Join(",", block.ExteriorBoundaryRingStarts)}] " +
            $"InteriorStarts=[{string.Join(",", block.InteriorBoundaryRingStarts)}]");
        foreach (int start in block.BoundaryRingStarts)
        {
            Console.WriteLine($"      ring start={start}:");
            int current = start;
            int guard = block.TriangleIndices.Count + 2;
            do
            {
                Console.WriteLine($"        edge={current} tri={SolidMesh.TriangleOf(current)} " +
                    $"a={mesh.OriginVertex(current)} b={mesh.DestVertex(current)}");
                if (guard-- <= 0) { Console.WriteLine("        (guard exceeded, aborting dump)"); break; }
                current = mesh.NextBoundaryHalfEdge(current);
            } while (current != start);
        }
    }

    static void TraceNextBoundaryHalfEdge(SolidMesh mesh, int boundaryHalfEdge)
    {
        int ghostBoundary = mesh.Twin(boundaryHalfEdge);
        int outgoingSpoke = SolidMesh.PrevInTriangle(ghostBoundary);
        int incomingSpoke = mesh.Twin(outgoingSpoke);
        int nextGhostBoundary = SolidMesh.PrevInTriangle(incomingSpoke);
        int result = mesh.Twin(nextGhostBoundary);
        Console.WriteLine($"        NextBoundaryHalfEdge({boundaryHalfEdge}): ghostBoundary={ghostBoundary} " +
            $"(tri={SolidMesh.TriangleOf(ghostBoundary)} owner={mesh.TriSurface[SolidMesh.TriangleOf(ghostBoundary)]} ghost={mesh.IsGhostTriangle(SolidMesh.TriangleOf(ghostBoundary))}) " +
            $"outgoingSpoke={outgoingSpoke} incomingSpoke={incomingSpoke} " +
            $"(tri={SolidMesh.TriangleOf(incomingSpoke)} owner={mesh.TriSurface[SolidMesh.TriangleOf(incomingSpoke)]} ghost={mesh.IsGhostTriangle(SolidMesh.TriangleOf(incomingSpoke))}) " +
            $"nextGhostBoundary={nextGhostBoundary} result={result}");
    }

    static void TraceRingWalk(SolidMesh mesh, SurfaceBlock block, int start)
    {
        Console.WriteLine($"    tracing ring walk for block={block.Index} start={start} " +
            $"triangleIndicesCount={block.TriangleIndices.Count}");
        int current = start;
        int guard = block.TriangleIndices.Count + 1;
        var visited = new HashSet<int>();
        do
        {
            int tri = SolidMesh.TriangleOf(current);
            int owner = mesh.TriSurface[tri];
            bool fixedNow = mesh.IsFixed(current);
            Console.WriteLine($"      step guard={guard} edge={current} tri={tri} owner={owner} " +
                $"IsFixed={fixedNow} a={mesh.OriginVertex(current)} b={mesh.DestVertex(current)} " +
                $"alreadyVisited={visited.Contains(current)}");
            if (guard-- <= 0 || !fixedNow || owner != block.Index)
            {
                Console.WriteLine("      -> ABORT (guard/unfixed/wrong-owner)");
                return;
            }
            if (!visited.Add(current))
            {
                Console.WriteLine("      -> REVISITED same edge without returning to start (loop but not closed)");
                return;
            }
            TraceNextBoundaryHalfEdge(mesh, current);
            current = mesh.NextBoundaryHalfEdge(current);
        } while (current != start);
        Console.WriteLine("      -> closed back to start");
    }

    static void DumpIncidentTriangles(SolidMesh mesh, int vertex)
    {
        Console.WriteLine($"    all incident triangles of vertex {vertex}:");
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            if (mesh.DeletedTriangles.Contains(t)) continue;
            int b0 = t * 3;
            bool has = mesh.TriVerts[b0] == vertex || mesh.TriVerts[b0 + 1] == vertex || mesh.TriVerts[b0 + 2] == vertex;
            if (!has) continue;
            bool ghost = mesh.IsGhostTriangle(t);
            int owner = mesh.TriSurface[t];
            var verts = (mesh.TriVerts[b0], mesh.TriVerts[b0 + 1], mesh.TriVerts[b0 + 2]);
            string fixedInfo = "";
            for (int c = 0; c < 3; c++)
                if (mesh.IsFixed(b0 + c))
                    fixedInfo += $" fixed({mesh.OriginVertex(b0 + c)}->{mesh.DestVertex(b0 + c)})";
            Console.WriteLine($"      tri={t} owner={owner} ghost={ghost} verts={verts}{fixedInfo}");
        }
    }

    static void DumpNearDuplicates(SolidMesh mesh, in Precision precision, int vertex)
    {
        var p = mesh.GetSearchPoint(vertex);
        for (int other = 0; other < mesh.VertexCount; other++)
        {
            if (other == vertex) continue;
            var diff = p - mesh.GetSearchPoint(other);
            double distSq = Vector256.Dot(diff, diff);
            if (distSq > 0 && distSq <= precision.PointThresholdSquared)
                Console.WriteLine($"    NEAR-DUPLICATE near vertex {vertex}: {other} distance={Math.Sqrt(distSq):F4}");
        }
    }
}

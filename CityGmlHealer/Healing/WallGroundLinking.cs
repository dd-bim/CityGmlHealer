using CityGmlElements.Elements;

using CityGmlGeometry;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Domänen-Links für Walls an Ground/Roof (LOD2-Kataster-Logik):
/// <list type="bullet">
/// <item>Ground: gemeinsame Fixed-Kante → senkrechte Extrusion der Grundrisskante.
///   Koplanare Walls derselben Solid-Komponente teilen EINE Extrusionskante (laengste
///   Ground-Naht der Gruppe), damit CR nicht N leicht verschiedene Vertikalebenen an
///   Fassaden-Splittern bekommt.</item>
/// <item>Roof: gemeinsame Fixed-Kante mit naeherungsweise horizontalem Verlauf → Traufe
///   (Z-Anker); schraege Giebelkanten werden bewusst ausgelassen.</item>
/// </list>
/// </summary>
internal static class WallGroundLinking
{
    /// <summary>
    /// Verknuepft Walls mit Ground-Extrusionskante und optionaler horizontaler Roof-Traufe.
    /// </summary>
    public static (int GroundLinks, int EavesLinks) LinkWalls(
        SolidMesh mesh, in Precision precision)
    {
        int groundLinks = LinkWallsToGroundEdges(mesh, in precision);
        int eavesLinks = LinkWallsToRoofEaves(mesh, in precision);
        return (groundLinks, eavesLinks);
    }

    /// <summary>
    /// Setzt Extrusions-Ground-Kanten je Wall. Zuerst pro Wall die eigenen Ground-Nähte sammeln,
    /// dann koplanare Walls derselben Komponente clustern und der gesamten Gruppe die laengste
    /// Ground-Kante zuweisen (eine Extrusionsebene pro Fassadenrichtung).
    /// </summary>
    public static int LinkWallsToGroundEdges(SolidMesh mesh, in Precision precision)
    {
        foreach (var block in mesh.Blocks)
        {
            block.ExtrusionGroundVertexA = -1;
            block.ExtrusionGroundVertexB = -1;
        }

        var groundEdges = new HashSet<(int a, int b)>();
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType != SurfaceType.Ground || block.TriangleIndices.Count == 0)
                continue;
            CollectFixedEdges(mesh, block, groundEdges);
        }
        if (groundEdges.Count == 0)
            return 0;

        // Wall-Bloecke mit Index in mesh.Blocks.
        var wallIndices = new List<int>();
        for (int i = 0; i < mesh.Blocks.Count; i++)
        {
            var b = mesh.Blocks[i];
            if (b.SurfaceType == SurfaceType.Wall && b.TriangleIndices.Count > 0)
                wallIndices.Add(i);
        }
        if (wallIndices.Count == 0)
            return 0;

        // Pro Wall: alle Ground-Nähte und die laengste.
        var wallGroundEdges = new List<(int a, int b)>[wallIndices.Count];
        for (int wi = 0; wi < wallIndices.Count; wi++)
        {
            var edges = new List<(int a, int b)>();
            var wallEdges = new HashSet<(int a, int b)>();
            CollectFixedEdges(mesh, mesh.Blocks[wallIndices[wi]], wallEdges);
            foreach (var edge in wallEdges)
            {
                if (groundEdges.Contains(edge))
                    edges.Add(edge);
            }
            wallGroundEdges[wi] = edges;
        }

        // Union-Find: koplanare Walls derselben Komponente.
        var parent = new int[wallIndices.Count];
        for (int i = 0; i < parent.Length; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b)
                parent[b] = a;
        }

        for (int i = 0; i < wallIndices.Count; i++)
        {
            var blockA = mesh.Blocks[wallIndices[i]];
            for (int j = i + 1; j < wallIndices.Count; j++)
            {
                var blockB = mesh.Blocks[wallIndices[j]];
                if (!AreCoplanarFacadeWalls(in precision, blockA, blockB))
                    continue;
                Union(i, j);
            }
        }

        // Pro Cluster: laengste Ground-Kante unter allen Mitgliedern.
        var clusterBest = new Dictionary<int, (int a, int b, double lenSq)>();
        for (int wi = 0; wi < wallIndices.Count; wi++)
        {
            int root = Find(wi);
            double bestLen = -1.0;
            int bestA = -1, bestB = -1;
            if (clusterBest.TryGetValue(root, out var existing))
            {
                bestLen = existing.lenSq;
                bestA = existing.a;
                bestB = existing.b;
            }

            foreach (var (a, b) in wallGroundEdges[wi])
            {
                double lenSq = HorizontalLengthSquared(mesh, a, b);
                if (lenSq > bestLen)
                {
                    bestLen = lenSq;
                    bestA = a;
                    bestB = b;
                }
            }

            if (bestA >= 0)
                clusterBest[root] = (bestA, bestB, bestLen);
        }

        // Zuweisen: Gruppen-Kante nur wenn die Wall-Geometrie auf deren Extrusionsebene liegt
        // (sonst 1m-Fehler wie g4s vtx=32: Splitter bekam Nachbar-Fassaden-Kante). Sonst eigene
        // laengste Ground-Naht; ohne Kompatibilitaet kein Link (Fit-Ebene im CR).
        double planeThr = Math.Max(precision.PlaneThreshold, 2.0 * precision.DecimalsThreshold);
        int linked = 0;
        for (int wi = 0; wi < wallIndices.Count; wi++)
        {
            int root = Find(wi);
            var block = mesh.Blocks[wallIndices[wi]];
            int assignA = -1, assignB = -1;

            if (clusterBest.TryGetValue(root, out var best)
                && WallLiesOnExtrusionEdge(mesh, block, best.a, best.b, planeThr))
            {
                assignA = best.a;
                assignB = best.b;
            }
            else
            {
                // Eigene laengste Ground-Naht (Fallback).
                double ownBest = -1.0;
                foreach (var (a, b) in wallGroundEdges[wi])
                {
                    double lenSq = HorizontalLengthSquared(mesh, a, b);
                    if (lenSq <= ownBest)
                        continue;
                    if (!WallLiesOnExtrusionEdge(mesh, block, a, b, planeThr))
                        continue;
                    ownBest = lenSq;
                    assignA = a;
                    assignB = b;
                }
            }

            if (assignA < 0)
                continue;
            block.ExtrusionGroundVertexA = assignA;
            block.ExtrusionGroundVertexB = assignB;
            linked++;
        }
        return linked;
    }

    /// <summary>
    /// True, wenn alle realen Vertices der Wall innerhalb von <paramref name="maxDistance"/> auf
    /// der Extrusionsebene der Ground-Kante liegen — verhindert Gruppen-Zuweisung einer
    /// geometrisch fremden Fassadenkante.
    /// </summary>
    private static bool WallLiesOnExtrusionEdge(
        SolidMesh mesh, SurfaceBlock block, int edgeA, int edgeB, double maxDistance)
    {
        if (!TryGetExtrusionPlane(mesh, edgeA, edgeB, out var normal, out double d))
            return false;
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseV = triangle * 3;
            for (int c = 0; c < 3; c++)
            {
                int v = mesh.TriVerts[baseV + c];
                if (v == SolidMesh.GhostVertex)
                    continue;
                var p = mesh.GetSearchPoint(v);
                double residual = Math.Abs(Vector256.Dot(normal, p) - d);
                if (residual > maxDistance)
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Zwei Walls derselben Solid-Komponente mit koplanarer (naeherungsweise vertikaler) Ebene
    /// gehoeren zur selben Fassaden-Gruppe und teilen eine Extrusionskante.
    /// </summary>
    private static bool AreCoplanarFacadeWalls(
        in Precision precision, SurfaceBlock a, SurfaceBlock b)
    {
        if (a.ComponentId != b.ComponentId || a.ComponentId < 0)
            return false;
        double dot = Math.Abs(a.Plane.NormalDot(b.Plane));
        if (dot < 0.995)
            return false;
        double dist = Math.Abs(b.Plane.DistanceToPoint(a.Plane.Origin));
        double thr = Math.Max(precision.PlaneThreshold, 2.0 * precision.DecimalsThreshold);
        return dist <= thr;
    }

    /// <summary>
    /// Setzt <see cref="SurfaceBlock.EavesRoofVertexA"/>/<see cref="SurfaceBlock.EavesRoofVertexB"/>
    /// auf die laengste mit einem Roof geteilte Fixed-Kante, die naeherungsweise horizontal ist
    /// (|Δz| ≤ max(PlaneThreshold, 2·DecimalsThreshold)). Giebel (schraege Kanten) werden ignoriert.
    /// Koplanare Walls teilen analog die laengste Traufe der Gruppe.
    /// </summary>
    public static int LinkWallsToRoofEaves(SolidMesh mesh, in Precision precision)
    {
        foreach (var block in mesh.Blocks)
        {
            block.EavesRoofVertexA = -1;
            block.EavesRoofVertexB = -1;
        }

        var roofEdges = new HashSet<(int a, int b)>();
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType != SurfaceType.Roof || block.TriangleIndices.Count == 0)
                continue;
            CollectFixedEdges(mesh, block, roofEdges);
        }
        if (roofEdges.Count == 0)
            return 0;

        double maxDz = Math.Max(precision.PlaneThreshold, 2.0 * precision.DecimalsThreshold);

        var wallIndices = new List<int>();
        for (int i = 0; i < mesh.Blocks.Count; i++)
        {
            var b = mesh.Blocks[i];
            if (b.SurfaceType == SurfaceType.Wall && b.TriangleIndices.Count > 0)
                wallIndices.Add(i);
        }
        if (wallIndices.Count == 0)
            return 0;

        var wallEavesEdges = new List<(int a, int b)>[wallIndices.Count];
        for (int wi = 0; wi < wallIndices.Count; wi++)
        {
            var edges = new List<(int a, int b)>();
            var wallEdges = new HashSet<(int a, int b)>();
            CollectFixedEdges(mesh, mesh.Blocks[wallIndices[wi]], wallEdges);
            foreach (var (a, b) in wallEdges)
            {
                if (!roofEdges.Contains((a, b)))
                    continue;
                if (!IsApproximatelyHorizontal(mesh, a, b, maxDz))
                    continue;
                edges.Add((a, b));
            }
            wallEavesEdges[wi] = edges;
        }

        var parent = new int[wallIndices.Count];
        for (int i = 0; i < parent.Length; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b)
                parent[b] = a;
        }

        for (int i = 0; i < wallIndices.Count; i++)
        {
            var blockA = mesh.Blocks[wallIndices[i]];
            for (int j = i + 1; j < wallIndices.Count; j++)
            {
                var blockB = mesh.Blocks[wallIndices[j]];
                if (!AreCoplanarFacadeWalls(in precision, blockA, blockB))
                    continue;
                Union(i, j);
            }
        }

        var clusterBest = new Dictionary<int, (int a, int b, double lenSq)>();
        for (int wi = 0; wi < wallIndices.Count; wi++)
        {
            int root = Find(wi);
            double bestLen = -1.0;
            int bestA = -1, bestB = -1;
            if (clusterBest.TryGetValue(root, out var existing))
            {
                bestLen = existing.lenSq;
                bestA = existing.a;
                bestB = existing.b;
            }

            foreach (var (a, b) in wallEavesEdges[wi])
            {
                double lenSq = HorizontalLengthSquared(mesh, a, b);
                if (lenSq > bestLen)
                {
                    bestLen = lenSq;
                    bestA = a;
                    bestB = b;
                }
            }

            if (bestA >= 0)
                clusterBest[root] = (bestA, bestB, bestLen);
        }

        // Traufe: Gruppen-Kante nur wenn die Wall-Vertices nahe der Trauf-Z liegen (sonst eigene).
        double eavesThr = Math.Max(precision.PlaneThreshold, 2.0 * precision.DecimalsThreshold);
        int linked = 0;
        for (int wi = 0; wi < wallIndices.Count; wi++)
        {
            int root = Find(wi);
            var block = mesh.Blocks[wallIndices[wi]];
            int assignA = -1, assignB = -1;

            if (clusterBest.TryGetValue(root, out var best)
                && WallCompatibleWithEavesEdge(mesh, block, best.a, best.b, eavesThr))
            {
                assignA = best.a;
                assignB = best.b;
            }
            else
            {
                double ownBest = -1.0;
                foreach (var (a, b) in wallEavesEdges[wi])
                {
                    double lenSq = HorizontalLengthSquared(mesh, a, b);
                    if (lenSq <= ownBest)
                        continue;
                    if (!WallCompatibleWithEavesEdge(mesh, block, a, b, eavesThr))
                        continue;
                    ownBest = lenSq;
                    assignA = a;
                    assignB = b;
                }
            }

            if (assignA < 0)
                continue;
            block.EavesRoofVertexA = assignA;
            block.EavesRoofVertexB = assignB;
            linked++;
        }
        return linked;
    }

    /// <summary>
    /// Traufkante: nur die Kanten-Endpunkte muessen zur Wall gehoeren bzw. die mittlere Z
    /// darf die Wall-Hoehen nicht verlassen (weicher als volle Extrusions-Planaritaet).
    /// </summary>
    private static bool WallCompatibleWithEavesEdge(
        SolidMesh mesh, SurfaceBlock block, int edgeA, int edgeB, double maxDz)
    {
        // Mindestens ein Endpunkt auf der Wall, und Δz der Kante schon horizontal geprueft.
        bool touches = false;
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseV = triangle * 3;
            for (int c = 0; c < 3; c++)
            {
                int v = mesh.TriVerts[baseV + c];
                if (v == edgeA || v == edgeB)
                    touches = true;
            }
        }
        if (!touches)
            return false;
        if (!TryGetEavesHorizontalPlane(mesh, edgeA, edgeB, out _, out double eavesZ))
            return false;
        // Vertices der Wall sollten nicht systematisch weit unter/ueber der Traufe liegen —
        // nur Endpunkte der Kante strikt; Z-Check der Kante selbst.
        var pa = mesh.GetSearchPoint(edgeA);
        var pb = mesh.GetSearchPoint(edgeB);
        return Math.Abs(pa[2] - eavesZ) <= maxDz && Math.Abs(pb[2] - eavesZ) <= maxDz;
    }

    /// <summary>
    /// Vertikale Ebene durch die Ground-Kante (Extrusions-Wand): Normale in XY, senkrecht zur Kante.
    /// Orientierung ist <b>kanonisch</b> (n_x &gt; 0, bzw. n_y &gt; 0 bei n_x≈0), unabhaengig von
    /// Wall-Fit/Stitching-Flip — damit teilen alle Walls mit derselben Ground-Kante bitgleiche
    /// (n,d) und CompactNearlyDuplicate im CR sie zu einer Gleichung zusammenfassen kann.
    /// </summary>
    public static bool TryGetExtrusionPlane(
        SolidMesh mesh, int vertexA, int vertexB,
        out Vector256<double> normal, out double d)
    {
        normal = default;
        d = 0;
        var pa = mesh.GetSearchPoint(vertexA);
        var pb = mesh.GetSearchPoint(vertexB);
        double dx = pb[0] - pa[0];
        double dy = pb[1] - pa[1];
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-12)
            return false;
        double nx = -dy / len;
        double ny = dx / len;
        // Kanonische Halbebene: verhindert Vorzeichen-Flip je Wall-Orientierung.
        if (nx < -1e-15 || (Math.Abs(nx) <= 1e-15 && ny < 0))
        {
            nx = -nx;
            ny = -ny;
        }
        normal = Vector256.Create(nx, ny, 0.0, 0.0);
        d = nx * pa[0] + ny * pa[1];
        return true;
    }

    /// <summary>
    /// Horizontale Ebene auf mittlerer Traufhoehe (nur fuer Vertices auf der Traufkante).
    /// </summary>
    public static bool TryGetEavesHorizontalPlane(
        SolidMesh mesh, int vertexA, int vertexB,
        out Vector256<double> normal, out double d)
    {
        normal = default;
        d = 0;
        var pa = mesh.GetSearchPoint(vertexA);
        var pb = mesh.GetSearchPoint(vertexB);
        double z = 0.5 * (pa[2] + pb[2]);
        // n = (0,0,1), d = z  →  n·p - d = p_z - z
        normal = Vector256.Create(0.0, 0.0, 1.0, 0.0);
        d = z;
        return true;
    }

    public static bool VertexIsOnLinkedEdge(int vertex, int edgeA, int edgeB)
        => vertex == edgeA || vertex == edgeB;

    private static bool IsApproximatelyHorizontal(
        SolidMesh mesh, int vertexA, int vertexB, double maxDz)
    {
        var pa = mesh.GetSearchPoint(vertexA);
        var pb = mesh.GetSearchPoint(vertexB);
        return Math.Abs(pa[2] - pb[2]) <= maxDz;
    }

    private static void CollectFixedEdges(SolidMesh mesh, SurfaceBlock block, HashSet<(int a, int b)> edges)
    {
        foreach (int triangle in block.TriangleIndices)
        {
            if (mesh.IsGhostTriangle(triangle))
                continue;
            int baseEdge = triangle * 3;
            for (int corner = 0; corner < 3; corner++)
            {
                int edge = baseEdge + corner;
                if (!mesh.IsFixed(edge))
                    continue;
                int a = mesh.OriginVertex(edge);
                int b = mesh.DestVertex(edge);
                if (a == b || a == SolidMesh.GhostVertex || b == SolidMesh.GhostVertex)
                    continue;
                edges.Add(a < b ? (a, b) : (b, a));
            }
        }
    }

    private static double HorizontalLengthSquared(SolidMesh mesh, int vertexA, int vertexB)
    {
        var pa = mesh.GetSearchPoint(vertexA);
        var pb = mesh.GetSearchPoint(vertexB);
        double dx = pb[0] - pa[0];
        double dy = pb[1] - pa[1];
        return dx * dx + dy * dy;
    }
}

using CityGmlGeometry;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 5: überflüssige (kollineare) Vertices entfernen -- ERST nach dem Stitching (Phase 3) und
/// dem Merge (Phase 4), weil während des Stitchings jeder Punkt als möglicher Kantenmatch gebraucht
/// wird (Nutzer-Vorgabe: vorher ausprobiert, führt zu Problemen).
///
/// Kandidat: ein Vertex mit GENAU zwei fixierten Kanten (ein einfacher Randring-Punkt, keine Ecke mit
/// mehr Nachbarn), deren beide Nachbarn (fast) auf einer Geraden mit dem Vertex liegen (Punkt-zu-
/// Gerade-Abstand ≤ <see cref="Precision.PointThreshold"/> -- derselbe Toleranzbegriff wie sonst im
/// Healer). Die eigentliche Netz-Mutation (Kantenflippen bis der Vertex nur noch seine beiden fixierten
/// Nachbarn berührt, dann Ersatz durch die direkte Kante) steckt in
/// <see cref="SolidMesh.TryRemoveVertex"/> -- rein topologisch, bewegt selbst KEINE 3D-Punkte (die
/// beiden Nachbarpunkte bleiben exakt an ihrer Stelle, nur der überflüssige Zwischenpunkt verschwindet
/// aus der Triangulation).
/// </summary>
public static class CollinearCleanup
{
    public static void RemoveRedundantVertices(in Precision precision, SolidMesh mesh)
    {
        bool anyRemoved;
        do
        {
            anyRemoved = false;
            var fixedFrom = CollectFixedIncidence(mesh);

            foreach (var (v, edges) in fixedFrom)
            {
                if (edges.Count != 2)
                    continue;

                int heA = edges[0], heB = edges[1];
                if (mesh.DeletedTriangles.Contains(SolidMesh.TriangleOf(heA)) ||
                    mesh.DeletedTriangles.Contains(SolidMesh.TriangleOf(heB)))
                    continue;
                if (mesh.OriginVertex(heA) != v || mesh.OriginVertex(heB) != v)
                    continue;

                int nA = mesh.DestVertex(heA);
                int nB = mesh.DestVertex(heB);
                if (nA == SolidMesh.GhostVertex || nB == SolidMesh.GhostVertex || nA == nB)
                    continue;

                int owner = mesh.TriSurface[SolidMesh.TriangleOf(heA)];
                if (owner < 0 || !IsNearlyCollinear(in precision, mesh, mesh.Blocks[owner], nA, v, nB))
                    continue;

                if (mesh.TryRemoveVertex(in precision, v, heA, heB))
                {
                    anyRemoved = true;
#if DEBUG
                    HealerDiagnostics.CollinearVerticesRemoved++;
#endif
                }
#if DEBUG
                else
                {
                    HealerDiagnostics.CollinearVerticesSkipped++;
                }
#endif
            }
        } while (anyRemoved);
    }

    /// <summary>
    /// Fixierte Kanten sind nur in EINER Richtung als solche markiert (siehe <see cref="SolidMesh.FindFixedEdge"/>) --
    /// für jede physische fixierte Kante wird deshalb sowohl der Ursprungs- als auch der Zielvertex mit
    /// je EINER von v ausgehenden Halbkante (Origin = v) eingetragen, damit beide Endpunkte unabhängig
    /// von der zufälligen Fixierungsrichtung korrekt gezählt werden. Ein <c>visitedEdges</c>-Set
    /// verhindert Doppelzählung für den (unerwarteten, aber nicht ausgeschlossenen) Fall, dass beide
    /// Richtungen einer Kante fixiert sind.
    /// </summary>
    private static Dictionary<int, List<int>> CollectFixedIncidence(SolidMesh mesh)
    {
        var result = new Dictionary<int, List<int>>();
        var visitedEdges = new HashSet<(int, int)>();

        void Add(int vertex, int he)
        {
            if (!result.TryGetValue(vertex, out var list))
                result[vertex] = list = [];
            list.Add(he);
        }

        int triangleCount = mesh.TriangleCount;
        for (int t = 0; t < triangleCount; t++)
        {
            if (mesh.DeletedTriangles.Contains(t))
                continue;

            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int he = baseE + c;
                if (!mesh.IsFixed(he))
                    continue;

                int a = mesh.OriginVertex(he);
                int b = mesh.DestVertex(he);
                if (a == SolidMesh.GhostVertex || b == SolidMesh.GhostVertex)
                    continue;

                var key = a < b ? (a, b) : (b, a);
                if (!visitedEdges.Add(key))
                    continue;

                Add(a, he);
                Add(b, mesh.Twin(he));
            }
        }

        return result;
    }

    /// <summary>Punkt-zu-Gerade-Abstand von <paramref name="v"/> zur Strecke <paramref name="a"/>-<paramref name="b"/>, direkt in 3D (die drei Punkte liegen ohnehin praktisch in derselben Ebene).</summary>
    private static bool IsNearlyCollinear(in Precision precision, SolidMesh mesh, SurfaceBlock block,
        int a, int v, int b)
    {
        var pa = mesh.GetSurfacePoint(block, a);
        var pv = mesh.GetSurfacePoint(block, v);
        var pb = mesh.GetSurfacePoint(block, b);

        var dir = pb - pa;
        double lenSq = Vector256.Sum(dir * dir);
        if (lenSq < 1e-20)
            return false;

        var toV = pv - pa;
        double t = Vector256.Sum(toV * dir) / lenSq;
        var proj = pa + (dir * Vector256.Create(t));
        var diff = pv - proj;
        double distSq = Vector256.Sum(diff * diff);

        return distSq <= precision.PointThresholdSquared;
    }
}

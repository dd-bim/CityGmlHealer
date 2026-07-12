using CityGmlGeometry;

using CityGmlHealer.Mesh;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 5: überflüssige (kollineare) Vertices entfernen -- ERST nach dem Stitching (Phase 3) und
/// dem Merge (Phase 4), weil während des Stitchings jeder Punkt als möglicher Kantenmatch gebraucht
/// wird (Nutzer-Vorgabe: vorher ausprobiert, führt zu Problemen).
///
/// NOCH NICHT IMPLEMENTIERT.
/// </summary>
public static class CollinearCleanup
{
    public static void RemoveRedundantVertices(in Precision precision, SolidMesh mesh)
    {
        // TODO: je Vertex mit genau 2 fixierten Kanten pruefen, ob beide (fast) kollinear sind
        // (Winkel-Schwelle ueber precision), dann per SolidMesh.Mutate.MergeVertex/SplitEdge entfernen.
    }
}

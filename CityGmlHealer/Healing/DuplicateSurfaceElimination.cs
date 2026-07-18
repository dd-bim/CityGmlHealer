using CityGmlHealer.Mesh;

namespace CityGmlHealer.Healing;

/// <summary>
/// Behebt einen Rand-Restfall, den <see cref="Stitching"/>s Party-Wall-Erkennung (<c>CanPair</c>)
/// bewusst offenlässt: zwei koplanare Flächen mit identischer (oder Teilmengen-)Randvertexmenge, die
/// <c>CanPair</c> korrekt als deckungsgleich ablehnt, deren beide Eigentümer aber -- über andere,
/// eindeutige Nachbarkanten -- bereits VOR diesem Aufruf in DERSELBEN finalen Solid-Komponente
/// vereinigt wurden. Anders als der reguläre, akzeptierte Party-Wall-Fall (zwei Kopien für ZWEI
/// SOLIDS, die getrennt bleiben sollen) deutet die Vereinigung in EINE Komponente auf eine echte
/// doppelt vorhandene <c>Face</c> in den Rohdaten hin (Root-Cause-Analyse an realen <c>DDn</c>-
/// Gebäuden, Stichprobe <c>DESNALK0q800226M</c>, siehe <c>doc/DevelopmentLog.md</c>). Ohne diese
/// Erkennung bleibt die betroffene Randkante eine für <see cref="HoleClosing"/> prinzipiell
/// unfüllbare entartete 2-Vertex-Schleife (ein "Loch" ohne Fläche).
///
/// <b>Erkennt NUR exakte Vertex-Identität/-Teilmenge, KEINE reine Flächenüberdeckung:</b> zwei
/// koplanare Flächen können sich in der Ebene erheblich überlappen, ohne dass eine Randvertexmenge
/// Teilmenge der anderen ist -- z. B. wenn beide von derselben Unterkante ausgehen, aber
/// unterschiedlich weit nach oben reichen und dabei unterschiedliche Zwischenpunkte verwenden
/// (Stichprobe <c>DESNALK0q5003JmO</c>, siehe DevelopmentLog Eintrag 39: der zugehörige
/// `hole-closing-failed`-Digon bleibt trotz eindeutig überlappender Geometrie bestehen, weil die
/// Vertex-Mengen <c>{16,17,22,23}</c> und <c>{7,8,16,17}</c> einander nicht enthalten). Eine echte
/// Flächenüberdeckungs-Erkennung (wie in <see cref="CityGmlHealer.Export.SolidValidation"/> für
/// Solid-Komponenten) wäre dafür nötig, ist aber bewusst NICHT Teil dieses Moduls -- höheres
/// Fehlerpotenzial (welche Fläche bei nur teilweiser statt vollständiger Überdeckung "gewinnt" ist
/// nicht mehr eindeutig) und noch nicht beauftragt.
///
/// Die Randvertexmenge wird über kanonische, bereits global deduplizierte Vertex-IDs verglichen
/// (kein Toleranzvergleich nötig -- <see cref="InitialGeometry"/>s 3D-Dedup hat dieselbe physische
/// Koordinate bereits auf dieselbe ID abgebildet). Sicherheitsbedingung (zwingend, verhindert eine
/// versehentliche Verschmelzung zweier bewusst getrennt zu haltender Solids): nur Kandidatenpaare MIT
/// bereits gleicher <see cref="SurfaceBlock.ComponentId"/> werden verglichen -- diese ID steht erst
/// nach der vorausgehenden BFS-Paritätspropagation in <see cref="Stitching.TryStitchAll"/> fest.
///
/// Die redundante Fläche wird vollständig entfernt (nicht nur ihre eine offene Kante künstlich
/// verbunden): danach ist die verbleibende Randkante der überlebenden Fläche entweder bereits
/// regulär gepaart, oder eine normale, von <see cref="HoleClosing"/> bereits beherrschte
/// Einzel-Eigentümer-Randlücke -- keine neue Füll-Logik nötig. Ein stillschweigendes Verbinden BEIDER
/// Digon-Kanten stattdessen wäre riskant: die vermutlich doppelte Fläche bliebe danach weiterhin
/// überlappend im exportierten Solid vorhanden, unbemerkt von Solid-Validierungs-Invariante 5 (prüft
/// nur Überlappungen ZWISCHEN Komponenten, keine Selbstüberdeckung innerhalb einer bereits
/// vereinigten Komponente).
/// </summary>
internal static class DuplicateSurfaceElimination
{
    internal readonly record struct EliminationFailure(string Reason, int Block = -1);

    /// <summary>
    /// Prüft nur Blöcke, die aktuell mindestens eine offene Halbkante besitzen (klein, meist 2-6) --
    /// eine vollständig regulär gepaarte Fläche kann per Definition keine redundante Digon-Kante
    /// mehr haben und muss nicht verglichen werden. Liefert <paramref name="changed"/> = <c>true</c>,
    /// wenn mindestens eine Fläche entfernt wurde (der Aufrufer muss danach neu stitchen, da sich
    /// <paramref name="openHalfEdges"/> dadurch ändert).
    /// </summary>
    internal static bool TryRemoveRedundantSurfaces(
        SolidMesh mesh, List<int> openHalfEdges, HealingLog? log,
        out bool changed, out EliminationFailure failure)
    {
        changed = false;
        failure = default;
        if (openHalfEdges.Count == 0)
            return true;

        var candidateBlocks = new SortedSet<int>();
        foreach (int edge in openHalfEdges)
        {
            int blockIndex = mesh.TriSurface[SolidMesh.TriangleOf(edge)];
            if (blockIndex >= 0)
                candidateBlocks.Add(blockIndex);
        }
        if (candidateBlocks.Count < 2)
            return true;

        var vertexSets = new Dictionary<int, HashSet<int>>();
        foreach (int blockIndex in candidateBlocks)
        {
            var block = mesh.Blocks[blockIndex];
            if (block.TriangleIndices.Count == 0 || block.ComponentId < 0)
                continue;
            var vertices = new HashSet<int>();
            foreach (int start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ring))
                {
                    failure = new EliminationFailure("duplicate-elimination-ring-failed", blockIndex);
                    return false;
                }
                foreach (int he in ring)
                    vertices.Add(mesh.OriginVertex(he));
            }
            vertexSets[blockIndex] = vertices;
        }

        var order = vertexSets.Keys.OrderBy(static b => b).ToList();
        var removed = new HashSet<int>();
        for (int i = 0; i < order.Count; i++)
        {
            int a = order[i];
            if (removed.Contains(a))
                continue;
            var blockA = mesh.Blocks[a];
            for (int j = i + 1; j < order.Count; j++)
            {
                int b = order[j];
                if (removed.Contains(b))
                    continue;
                var blockB = mesh.Blocks[b];
                if (blockA.ComponentId != blockB.ComponentId)
                    continue;

                var setA = vertexSets[a];
                var setB = vertexSets[b];
                bool aSubsetOfB = setA.IsSubsetOf(setB);
                bool bSubsetOfA = setB.IsSubsetOf(setA);
                if (!aSubsetOfB && !bSubsetOfA)
                    continue;

                int redundant = aSubsetOfB && bSubsetOfA
                    ? PickRedundant(blockA, blockB)
                    : aSubsetOfB ? a : b;

                RemoveBlockGeometry(mesh, mesh.Blocks[redundant]);
                removed.Add(redundant);
                if (log is not null) log.DuplicateSurfacesRemoved++;
                changed = true;
                if (redundant == a)
                    break;
            }
        }

        return true;
    }

    /// <summary>Deterministischer Survivor bei exakt gleicher Randvertexmenge, analog
    /// <see cref="SurfaceMerge"/>: eine synthetische Fläche (kein CityGML-Ursprung) weicht bevorzugt
    /// einer Original-Fläche, sonst bleibt die frühere <see cref="SurfaceBlock.SourceSurfaceIndex"/>
    /// erhalten.</summary>
    private static int PickRedundant(SurfaceBlock blockA, SurfaceBlock blockB)
    {
        if (blockA.SourceSurfaceIndex < 0 && blockB.SourceSurfaceIndex >= 0) return blockA.Index;
        if (blockB.SourceSurfaceIndex < 0 && blockA.SourceSurfaceIndex >= 0) return blockB.Index;
        return blockA.SourceSurfaceIndex <= blockB.SourceSurfaceIndex ? blockB.Index : blockA.Index;
    }

    /// <summary>Leert einen Block vollständig (Dreiecke gelöscht, keine Randringe mehr) -- bleibt als
    /// leerer Platzhalter in <see cref="SolidMesh.Blocks"/> stehen (Index-Stabilität für alle anderen
    /// Blöcke), wird von jeder nachfolgenden Phase und beim Export bereits über
    /// <c>TriangleIndices.Count == 0</c> übersprungen (etabliertes Muster, siehe
    /// <see cref="SurfaceMerge"/>s Behandlung der aufgegangenen Fläche).</summary>
    private static void RemoveBlockGeometry(SolidMesh mesh, SurfaceBlock block)
    {
        foreach (int triangle in block.TriangleIndices.ToArray())
            mesh.DeleteTriangle(triangle);
        block.BoundaryRingStarts.Clear();
        block.ExteriorBoundaryRingStarts.Clear();
        block.InteriorBoundaryRingStarts.Clear();
        block.OriginalPointOfVertex.Clear();
        block.PlaneFitGroups.Clear();
        block.Count = 0;
        block.FullyStitched = false;
    }
}

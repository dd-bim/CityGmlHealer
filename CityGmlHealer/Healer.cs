using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

namespace CityGmlHealer;

/// <summary>
/// Zentraler Healer-Einstiegspunkt. Kernidee (siehe Memory
/// <c>plan_solid_wide_triangle_structure</c> RESET-Abschnitt für die Vorgeschichte): EIN globales
/// Dreiecksnetz (<see cref="SolidMesh"/>) für das ganze <see cref="BuildingPart"/>, statt N getrennter
/// Pro-Flaeche-Strukturen. Pipeline-Reihenfolge (bewaehrt, nur die Traegerstruktur ist neu):
/// <list type="number">
/// <item>Globale 3D-Deduplizierung + Ebenen-Fitting (<see cref="InitialGeometry"/>). Die Originalkoordinaten
///   bleiben unveraendert; alle Folgeschritte verwenden virtuelle Vertex-IDs.</item>
/// <item><see cref="SurfaceIngest"/>: JEDE Flaeche unabhaengig in <see cref="SolidMesh"/> einfuegen
///   (inkl. Constrain), jeder Ring bleibt einzeln referenzierbar
///   (<see cref="SurfaceBlock.BoundaryRingStarts"/>).</item>
/// <item><see cref="Stitching"/>: EIN globaler Durchlauf, ERST wenn alle Flaechen im Netz sind. BFS je
///   Zusammenhangskomponente (<see cref="SurfaceBlock.ComponentId"/> -- ein BuildingPart kann in
///   mehrere, sich hoechstens an einzelnen Kanten beruehrende Solids zerfallen, Nutzer-Erkenntnis),
///   verwurzelt an einer Ground- oder eindeutig nach oben zeigenden Roof-Flaeche (nie gespiegelt) --
///   Stitching und Orientierungspropagation sind hier EIN Schritt, kein zweiter Cross-Check-Durchlauf.
///   Liefert zusätzlich alle noch offenen Randkanten für die nächste Phase.</item>
/// <item><see cref="HoleClosing"/> vereinheitlicht zuerst kollineare Randsegmentierungen
///   (A-C gegenüber A-B-C) durch lokale Splits und erneutes Stitching. Erst danach gilt jeder
///   verbleibende geschlossene Randzyklus als echtes Loch. Lochschluss bleibt VOR Merge, damit Merge
///   keine Loch-Sonderregeln braucht; ein echtes Loch wird genau wie eine
///   normale Flaechen-Erzeugung behandelt (Ghost-Randkette gibt die Polygongrenze vor, ihre Punkte
///   die Ebene), neue Flaeche bekommt <see cref="CityGmlElements.Elements.SurfaceType.None"/>.</item>
/// <item><see cref="SurfaceMerge"/>: koplanare, gestitchte Nachbarn verschmelzen nach gruppiertem
///   Plane-Fit durch vollständige Neu-Triangulation der vereinigten Randpolygone. Gemeinsame Nähte,
///   innere Strukturen und reine Seam-Vertices entfallen; 3D-Punkte werden dabei NICHT bewegt. Eine
///   Lochflaeche (SurfaceType.None) darf dabei mit JEDEM Nachbarn verschmelzen (nicht nur
///   gleichartigen), faellt selbst weg, der Nachbar behaelt seinen Typ. Zwei urspruengliche
///   attribuierte Surfaces werden nicht verschmolzen, weil geometrieabhaengige Attribute dadurch
///   unbemerkt veralten koennten.</item>
/// <item><see cref="CollinearCleanup"/> als eigene solid-weite Vereinfachungsphase: Jede physische
///   Solidkante wird auf entfernbaren Zwischenvertices untersucht. Bei einem Treffer werden alle
///   angrenzenden Surfaces gemeinsam und transaktional ohne diesen Vertex neu trianguliert. Dieser
///   Schritt kann das Solid erheblich vereinfachen und liegt bewusst erst nach Stitching, Lochschluss
///   und Merge, weil diese Phasen jeden Punkt noch als moeglichen Kantenmatch benoetigen.</item>
/// <item><see cref="CoordinateRepair"/> (Ende): bestimmt pro virtueller Vertex-ID genau eine auf
///   <see cref="Precision.Decimals"/> gerundete Koordinate und validiert sie gegen ALLE verbindlichen
///   anliegenden Ebenen. Nur unloesbare Plane-Zwaenge werden priorisiert gelockert; betroffene
///   nicht-dreieckige Surfaces werden als mehrere Dreieckspolygone derselben semantischen Surface
///   exportiert.</item>
/// </list>
/// Lokale 2D-Koordinaten werden nirgends dauerhaft gespeichert, sondern bei Bedarf aus den (bis dahin
/// unveraenderten) 3D-Punkten ueber <c>Plane.ProjectToLocal</c> neu berechnet.
/// </summary>
public static class Healer
{
    /// <summary>
    /// Liefert bei Erfolg EIN ODER MEHRERE geheilte <see cref="BuildingPart"/>s -- ein Eingabe-
    /// BuildingPart kann in mehrere, sich höchstens an einzelnen Kanten berührende Solids zerfallen
    /// (z. B. Haupthaus + Anbau), siehe <see cref="Healing.Stitching"/>-Typ-Doku und
    /// <see cref="Mesh.SurfaceBlock.ComponentId"/>. Bei Misserfolg immer genau ein Element (das
    /// unveränderte Original), damit Aufrufer einheitlich auf das QualityResult zugreifen können.
    /// </summary>
    public static bool TryHeal(in Precision precision, BuildingPart buildingPart,
        out BuildingPart[] healedBuildingParts, HealingMetrics? metrics = null)
    {
        healedBuildingParts = [buildingPart];

        if (!buildingPart.IsValid || !buildingPart.HasValidLayout())
            return false;

        try
        {
            var mesh = new SolidMesh(buildingPart.Points, buildingPart.Anchor);

            bool prepared;
            SurfaceRingData?[] perSurfaceRings;
            using (metrics?.Measure(HealingPhase.InitialGeometry) ?? default)
                prepared = InitialGeometry.TryPrepare(
                    in precision, buildingPart, mesh, out perSurfaceRings);
            if (!prepared)
                return false;

            bool ingested;
            using (metrics?.Measure(HealingPhase.SurfaceIngest) ?? default)
                ingested = SurfaceIngest.TryIngestAll(
                    in precision, mesh, buildingPart, perSurfaceRings);
            if (!ingested)
                return false;

            List<int> openHalfEdges = [];
            bool boundariesAligned = false;
            using (metrics?.Measure(HealingPhase.StitchingAndBoundaryAlignment) ?? default)
            {
                for (int guard = 0; guard < 16; guard++)
                {
                    if (!Stitching.TryStitchAll(mesh, out openHalfEdges))
                        return false;
                    if (!HoleClosing.TryAlignOpenBoundaries(
                        in precision, mesh, openHalfEdges, out bool changed))
                        return false;
                    if (!changed)
                    {
                        boundariesAligned = true;
                        break;
                    }
                }
            }
            if (!boundariesAligned)
                return false;

            using (metrics?.Measure(HealingPhase.HoleClosing) ?? default)
                if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges))
                    return false;

            // Neue Lochflächen (eine plane Surface oder mehrere Ear-Clipping-Dreiecke) werden erst
            // durch diesen vollständigen Durchlauf orientiert und ihrer Solid-Komponente zugeordnet.
            if (openHalfEdges.Count > 0)
            {
                using (metrics?.Measure(HealingPhase.Restitching) ?? default)
                    if (!Stitching.TryStitchAll(mesh, out var remainingOpen)
                        || remainingOpen.Count != 0)
                        return false;
            }

            using (metrics?.Measure(HealingPhase.SurfaceMerge) ?? default)
                SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh, buildingPart);

            // Eigene Hauptphase: solid-weite Kantenvereinfachung mit gemeinsamer, transaktionaler
            // Neu-Triangulation aller an den entfernten Zwischenvertex angrenzenden Surfaces.
            using (metrics?.Measure(HealingPhase.CollinearCleanup) ?? default)
                if (!CollinearCleanup.TrySimplifySolidEdges(in precision, mesh))
                    return false;

            using (metrics?.Measure(HealingPhase.CoordinateRepair) ?? default)
                if (!CoordinateRepair.TryRecalculateMultiPlanePoints(in precision, mesh))
                    return false;

#if DEBUG
            // Netz-Snapshot VOR dem Export -- nuetzlich, weil Export (Ring-Rekonstruktion) bei einem
            // Fehler kein BuildingPart liefert; der rohe Dreiecksexport funktioniert unabhaengig davon.
            string debugName = $"{buildingPart.BuildingGmlId}{(string.IsNullOrEmpty(buildingPart.PartGmlId) ? "" : $"_{buildingPart.PartGmlId}")}";
            mesh.WriteObj(debugName, System.IO.Path.GetDirectoryName(Environment.ProcessPath), "mesh");
#endif

            bool exported;
            using (metrics?.Measure(HealingPhase.SurfaceExport) ?? default)
                exported = Export.SurfaceExport.TryCreateHealedBuildingParts(
                    in precision, buildingPart, mesh, out healedBuildingParts);
#if DEBUG
            if (exported)
            {
                HealerDiagnostics.SolidsTotal += healedBuildingParts.Length;
                if (healedBuildingParts.Length > 1)
                    HealerDiagnostics.MultiSolidBuildingParts++;
            }
#endif
            return exported;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Exception during healing (CityGmlHealer): {ex}");
            healedBuildingParts = [buildingPart];
            return false;
        }
    }
}

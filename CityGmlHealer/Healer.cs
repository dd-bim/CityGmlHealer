using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

namespace CityGmlHealer;

/// <summary>
/// Neuer Healer-Einstiegspunkt, parallel zu <c>CityGMLBuildingPartHealer.BuildingPartSolid.TryHeal</c>
/// (siehe citygml2sqlite <c>--healer</c>-Schalter). Kernidee (siehe Memory
/// <c>plan_solid_wide_triangle_structure</c> RESET-Abschnitt für die Vorgeschichte): EIN globales
/// Dreiecksnetz (<see cref="SolidMesh"/>) für das ganze <see cref="BuildingPart"/>, statt N getrennter
/// Pro-Flaeche-Strukturen. Pipeline-Reihenfolge (bewaehrt, nur die Traegerstruktur ist neu):
/// <list type="number">
/// <item>Dedup + Ebenen-Fitting (<see cref="Dedup"/>) -- 3D-Punkte werden hier das letzte Mal vor
///   Phase 7 veraendert.</item>
/// <item><see cref="SurfaceIngest"/>: JEDE Flaeche unabhaengig in <see cref="SolidMesh"/> einfuegen
///   (inkl. Constrain), jeder Ring bleibt einzeln referenzierbar
///   (<see cref="SurfaceBlock.BoundaryRingStarts"/>).</item>
/// <item><see cref="Stitching"/>: EIN globaler Durchlauf, ERST wenn alle Flaechen im Netz sind. BFS je
///   Zusammenhangskomponente (<see cref="SurfaceBlock.ComponentId"/> -- ein BuildingPart kann in
///   mehrere, sich hoechstens an einzelnen Kanten beruehrende Solids zerfallen, Nutzer-Erkenntnis),
///   verwurzelt an einer Ground- oder eindeutig nach oben zeigenden Roof-Flaeche (nie gespiegelt) --
///   Stitching und Orientierungspropagation sind hier EIN Schritt, kein zweiter Cross-Check-Durchlauf.
///   Liefert zusaetzlich alle offenen (nicht verknuepften) Randkanten UND alle voellig isolierten (mit
///   niemandem verknuepften) Bloecke fuer die naechste Phase.</item>
/// <item><see cref="OverlapResolution"/>: behandelt isolierte Bloecke, die koplanar UND vollstaendig
///   innerhalb eines anderen Blocks liegen (z. B. eine Gaubendeckflaeche redundant ueber der
///   Dachflaeche) -- wird als Lochring in den Host hineingestanzt, Host neu trianguliert, Gast
///   geloescht, danach erneut gestitcht. Der andere vom Nutzer beschriebene Fall (offene Wandoeffnung
///   OHNE koplanare Deckflaeche irgendwo im Solid) ist bewusst NICHT behandelt.</item>
/// <item><see cref="HoleClosing"/> (Nutzer-Vorgabe: VOR Merge, damit Merge keine Loch-Sonderregeln
///   braucht): jede offene Randkante gehoert zu einem echten Loch im Solid -- wird genau wie eine
///   normale Flaechen-Erzeugung behandelt (Ghost-Randkette gibt die Polygongrenze vor, ihre Punkte
///   die Ebene), neue Flaeche bekommt <see cref="CityGmlElements.Elements.SurfaceType.None"/>.</item>
/// <item><see cref="SurfaceMerge"/>: koplanare, gestitchte Nachbarn verschmelzen -- reine
///   Netzoperation (fixierte Kante + ueberfluessige Vertices entfernen), KEINE Punktbewegung. Eine
///   Lochflaeche (SurfaceType.None) darf dabei mit JEDEM Nachbarn verschmelzen (nicht nur
///   gleichartigen), faellt selbst weg, der Nachbar behaelt seinen Typ.</item>
/// <item>Kollinearpunkt-Bereinigung -- ERST jetzt (nicht vorher, siehe Nutzer-Vorgabe), weil Stitching
///   jeden Punkt als moeglichen Kantenmatch braucht.</item>
/// <item><see cref="CoordinateRepair"/> (Ende): letzte Stelle, an der 3D-Punkte bewegt werden
///   (Mehrebenen-Punkte per Ebenenschnitt neu berechnen).</item>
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
    /// unveränderte Original), damit Aufrufer wie <c>citygml2sqlite</c> weiterhin einheitlich auf
    /// <c>[0].BuildingPartErrors</c> zugreifen können.
    /// </summary>
    public static bool TryHeal(in Precision precision, int cityGmlFileSqlId, int buildingSqlId,
        BuildingPart buildingPart, out BuildingPart[] healedBuildingParts)
    {
        healedBuildingParts = [buildingPart];

        if (buildingPart.BuildingPartErrors != BuildingPartError.None)
            return false;

        try
        {
            var mesh = new SolidMesh();

            if (!Dedup.TryCollectAndDeduplicate(in precision, buildingPart, mesh, out var perSurfaceRings))
                return false;

            if (!SurfaceIngest.TryIngestAll(in precision, mesh, buildingPart, perSurfaceRings))
                return false;

            if (!Stitching.TryStitchAll(mesh, out var openHalfEdges, out var isolatedBlocks))
                return false;

            // 3b. Solange isolierte Bloecke gefunden UND erfolgreich als Loch in einen koplanaren Host
            // gestanzt wurden, erneut stitchen (deckt verschachtelte Faelle ab, z. B. zwei redundante
            // Deckflaechen uebereinander). Kleine feste Obergrenze als Deadlock-Schutz, kein legitimer
            // Fall sollte sie je erreichen.
            for (int guard = 0; guard < 8 && isolatedBlocks.Count > 0; guard++)
            {
                if (!OverlapResolution.TryStampOverlaps(in precision, mesh, isolatedBlocks, out bool changed))
                    return false;
                if (!changed)
                    break;
                if (!Stitching.TryStitchAll(mesh, out openHalfEdges, out isolatedBlocks))
                    return false;
            }

            if (!HoleClosing.TryCloseRemainingHoles(in precision, mesh, openHalfEdges))
                return false;

            SurfaceMerge.MergeCoplanarNeighbors(in precision, mesh);

            CollinearCleanup.RemoveRedundantVertices(in precision, mesh);

            CoordinateRepair.RecalculateMultiPlanePoints(in precision, mesh);

#if DEBUG
            // Netz-Snapshot VOR dem Export -- nuetzlich, weil Export (Ring-Rekonstruktion) bei einem
            // Fehler kein BuildingPart liefert; der rohe Dreiecksexport funktioniert unabhaengig davon.
            string debugName = $"{buildingPart.BuildingGmlId}{(string.IsNullOrEmpty(buildingPart.PartGmlId) ? "" : $"_{buildingPart.PartGmlId}")}";
            mesh.WriteObj(debugName, System.IO.Path.GetDirectoryName(Environment.ProcessPath), "mesh");
#endif

            bool exported = Export.SurfaceExport.TryCreateHealedBuildingParts(in precision, buildingPart, mesh, out healedBuildingParts);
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

namespace CityGmlHealer;

#if DEBUG
/// <summary>
/// DEBUG-only Zähler über alle von <see cref="Healer"/> geheilten Buildings eines Laufs, zentral
/// statt pro Phase in eigenen Klassen. Wird von
/// <c>CityGmlHealerApp.Program</c> am Ende des Laufs ausgegeben.
///
/// Zwei Gruppen von Feldern mit unterschiedlicher Quelle. Die in <see cref="RecordSuccess"/>
/// aggregierten Felder (Solids, Boundary-Alignment, Lochschluss-Erfolge, Merges, Kollinear-Entfernung,
/// Koordinatenverschiebung) werden EINMAL aus dem ohnehin vorhandenen
/// <see cref="HealingResult.Log"/> abgeleitet statt zusätzlich in den Heilungsphasen selbst
/// hochgezählt -- zwei Zählwege für denselben Sachverhalt wären nur eine Quelle für künftiges
/// Auseinanderlaufen. Die übrigen Felder (Kollinear-CDT-Kantensplits, Fehlschlagzähler,
/// Ebenenlockerung) haben keine Entsprechung im erfolgspfad-only <c>HealingLog</c> -- Fehlschläge
/// insbesondere, denn ein gescheiterter Zwischenschritt bedeutet nicht zwingend, dass der gesamte
/// Heal-Aufruf scheitert -- und werden direkt an ihrer Ursprungsstelle gezählt.
/// </summary>
public static class HealerDiagnostics
{
    public static int MultiSolidBuildingParts;
    public static int SolidsTotal;

    public static int InsertionEdgeSplits;
    public static int BoundaryVerticesInserted;
    public static int HolesFilledViaPlane;
    public static int HolesFilledViaEarClip;
    public static int HoleFillFailed;

    public static int SurfaceMerges;

    public static int CollinearVerticesRemoved;
    public static int CollinearVerticesSkipped;

    public static int CoordinateRepairApplied;
    public static int CoordinateRepairFailed;
    public static int CoordinatePlaneConstraintsRelaxed;
    public static int CoordinateSurfacesTriangulated;

    /// <summary>Speist alle aus <see cref="HealingLog"/> ableitbaren Zähler aus EINEM erfolgreich
    /// geheilten Building -- einzige Stelle, die diese Felder hochzählt (siehe Typ-Doku). Bewusst erst
    /// nach bestandener <c>SolidValidation</c> aufgerufen, damit <c>SolidsTotal</c> und
    /// <c>RunMetrics.OutputSolids</c> dieselben Solids zählen.</summary>
    public static void RecordSuccess(int solidCount, HealingLog log)
    {
        SolidsTotal += solidCount;
        if (solidCount > 1) MultiSolidBuildingParts++;
        BoundaryVerticesInserted += log.BoundaryVerticesInserted;
        HolesFilledViaPlane += log.HolesFilledViaPlane;
        HolesFilledViaEarClip += log.HolesFilledViaEarClip;
        SurfaceMerges += log.SurfaceMerges.Count;
        CollinearVerticesRemoved += log.CollinearVerticesRemoved;
        CoordinateRepairApplied += log.CoordinatesMoved;
    }

    public static void PrintSummary()
    {
        Console.WriteLine("=== CityGmlHealer (neu) Diagnostics ===");
        Console.WriteLine($"  Mehrere Solids pro BuildingPart: {MultiSolidBuildingParts} Parts, {SolidsTotal} Solids gesamt");
        Console.WriteLine($"  SurfaceIngest: {InsertionEdgeSplits} vorhandene CDT-Kanten bei Punkteinfuegung geteilt");
        Console.WriteLine($"  BoundaryAlignment: {BoundaryVerticesInserted} kollineare Randvertices eingefuegt");
        Console.WriteLine($"  HoleClosing: {HolesFilledViaPlane} via gemeinsamer Ebene, {HolesFilledViaEarClip} via Ear-Clipping, {HoleFillFailed} fehlgeschlagen");
        Console.WriteLine($"  SurfaceMerge: {SurfaceMerges} koplanare Nachbarn verschmolzen");
        Console.WriteLine($"  CollinearCleanup: {CollinearVerticesRemoved} Solidkanten-Vertices entfernt, {CollinearVerticesSkipped} transaktional verworfen");
        Console.WriteLine($"  CoordinateRepair: {CoordinateRepairApplied} Rastervertices neu berechnet, {CoordinatePlaneConstraintsRelaxed} Plane-Zwaenge gelockert, {CoordinateSurfacesTriangulated} Surfaces als Dreiecke exportiert, {CoordinateRepairFailed} fehlgeschlagen");
    }
}
#endif

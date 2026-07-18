namespace CityGmlHealer;

#if DEBUG
/// <summary>
/// DEBUG-only Batch-Zähler über alle mit dem neuen Healer (<see cref="Healer"/>) geheilten
/// BuildingParts eines Laufs, zentral statt pro Phase in eigenen Klassen. Wird von
/// <c>citygml2sqlite.Program</c> am Ende des Laufs ausgegeben.
///
/// Zwei Gruppen von Feldern mit unterschiedlicher Quelle: die in <see cref="RecordSuccess"/>
/// aggregierten Felder (Solids, Boundary-Alignment, Lochschluss-Erfolge, Merges, Kollinear-Entfernung,
/// Koordinatenverschiebung) werden NICHT mehr einzeln in den Heilungsphasen hochgezählt, sondern hier
/// EINMAL aus dem bereits vorhandenen <see cref="HealingResult.Log"/> abgeleitet -- vorher zählten
/// Phase und <c>HealingLog</c> (Quality-ADE-Heilungsdokumentation, läuft seit deren Einführung in
/// jeder Konfiguration) denselben Sachverhalt an derselben Stelle im Code zweifach mit, eine Quelle
/// für künftiges Auseinanderlaufen ohne Nutzen. Die übrigen Felder (Kollinear-CDT-Kantensplits,
/// Fehlschlagzähler, Ebenenlockerung) haben keine Entsprechung im erfolgspfad-only <c>HealingLog</c>
/// (Fehlschläge insbesondere: ein gescheiterter Zwischenschritt bedeutet nicht zwingend, dass der
/// gesamte Heal-Aufruf scheitert) und werden weiterhin direkt an ihrer Ursprungsstelle gezählt.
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
    /// geheilten Building -- einzige Stelle, die diese Felder hochzählt (siehe Typ-Doku). Bewusst nur
    /// bei tatsächlichem Erfolg aufgerufen: vorher wurden Solid-Zahlen schon vor der abschließenden
    /// <c>SolidValidation</c> gezählt, dadurch wich <c>SolidsTotal</c> von den erst nach bestandener
    /// Validierung erhöhten <c>RunMetrics.OutputSolids</c> ab -- diese Umstellung behebt das nebenbei.</summary>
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

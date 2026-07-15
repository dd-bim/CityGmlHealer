namespace CityGmlHealer;

#if DEBUG
/// <summary>
/// DEBUG-only Batch-Zähler über alle mit dem neuen Healer (<see cref="Healer"/>) geheilten
/// BuildingParts eines Laufs, zentral statt pro Phase in eigenen Klassen. Wird von den einzelnen <c>Healing</c>-Phasen
/// direkt hochgezählt und von <c>citygml2sqlite.Program</c> am Ende des Laufs ausgegeben.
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

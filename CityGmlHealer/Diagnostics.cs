namespace CityGmlHealer;

#if DEBUG
/// <summary>
/// DEBUG-only Batch-Zähler über alle mit dem neuen Healer (<see cref="Healer"/>) geheilten
/// BuildingParts eines Laufs -- analog zu den vielen <c>...Diagnostics.PrintSummary()</c>-Klassen des
/// Alt-Healers (siehe CLAUDE.md), hier zentral statt pro Phase in eigenen Klassen, da die neue Pipeline
/// insgesamt deutlich kompakter ist als der Vorgänger. Wird von den einzelnen <c>Healing</c>-Phasen
/// direkt hochgezählt und von <c>citygml2sqlite.Program</c> am Ende des Laufs ausgegeben.
/// </summary>
public static class HealerDiagnostics
{
    public static int MultiSolidBuildingParts;
    public static int SolidsTotal;

    public static int OverlapsStamped;

    public static int HolesFilledViaPlane;
    public static int HolesFilledViaEarClip;
    public static int HoleFillFailed;

    public static int SurfaceMerges;

    public static int CollinearVerticesRemoved;
    public static int CollinearVerticesSkipped;

    // Feingranulare Fehlschlagsgruende innerhalb SolidMesh.TryRemoveVertex.
    public static int CollinearFail_GridFailed;
    public static int CollinearFail_FlipFailed;

    public static int CoordinateRepairApplied;
    public static int CoordinateRepairFailed;

    public static void PrintSummary()
    {
        Console.WriteLine("=== CityGmlHealer (neu) Diagnostics ===");
        Console.WriteLine($"  Mehrere Solids pro BuildingPart: {MultiSolidBuildingParts} Parts, {SolidsTotal} Solids gesamt");
        Console.WriteLine($"  OverlapResolution: {OverlapsStamped} isolierte Bloecke als Loch gestanzt");
        Console.WriteLine($"  HoleClosing: {HolesFilledViaPlane} via gemeinsamer Ebene, {HolesFilledViaEarClip} via Ear-Clipping, {HoleFillFailed} fehlgeschlagen");
        Console.WriteLine($"  SurfaceMerge: {SurfaceMerges} koplanare Nachbarn verschmolzen");
        Console.WriteLine($"  CollinearCleanup: {CollinearVerticesRemoved} Vertices entfernt, {CollinearVerticesSkipped} Kandidaten uebersprungen (reflex/nicht-uniform)");
        Console.WriteLine($"    davon Grid={CollinearFail_GridFailed}, Flip/Endstruktur={CollinearFail_FlipFailed}");
        Console.WriteLine($"  CoordinateRepair: {CoordinateRepairApplied} Vertices neu berechnet, {CoordinateRepairFailed} Kombinationen verworfen (parallel/zu grosse Abweichung)");
    }
}
#endif

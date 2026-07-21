namespace CityGmlHealer;

/// <summary>
/// Sammelt während EINES <see cref="Healer.Heal"/>-Durchlaufs die tatsächlich ausgeführten
/// Reparaturen für die Quality ADE-Heilungsdokumentation (Stufe B, siehe CLAUDE.md „Fehler- und
/// Qualitätsmodell") -- läuft in JEDER Konfiguration, anders als die DEBUG-only-Batchzähler in
/// <c>HealerDiagnostics</c> (die bleiben daneben bestehen und zählen lauf-weit statt je Building).
/// Granularitätsregel: Massenoperationen nur als Zähler (werden zu EINER aggregierten
/// <c>RepairAction</c> je Building), surface-identitätsrelevante Ereignisse als Einzeleinträge
/// (werden zu <c>RepairAction</c>s an der jeweiligen Ausgabe-Surface).
/// </summary>
public sealed class HealingLog
{
    /// <summary>Kollineare Randvertices, die das Boundary-Alignment eingefügt hat.</summary>
    public int BoundaryVerticesInserted;

    /// <summary>Entbehrliche Solidkanten-Vertices, die <c>CollinearCleanup</c> entfernt hat.</summary>
    public int CollinearVerticesRemoved;

    /// <summary>Vertices, deren Endkoordinate durch Mehrebenen-Zwang über die reine Rasterrundung
    /// hinaus verschoben wurde, plus die größte dabei aufgetretene Verschiebung (Meter).</summary>
    public int CoordinatesMoved;
    public double MaxCoordinateShift;

    /// <summary>Geschlossene echte Löcher je Methode. Bewusst als Aggregat AM LOG (nicht nur als
    /// Block-Flag): eine Lochfläche kann später von <c>SurfaceMerge</c> in einen semantischen
    /// Nachbarn aufgehen und erreicht den Export dann nicht mehr.</summary>
    public int HolesFilledViaPlane;
    public int HolesFilledViaEarClip;

    /// <summary>Ein Merge-Ereignis: Quellflächen-Index (global, Building-weit) des Überlebenden und
    /// des Aufgegangenen (−1 = synthetische Lochfläche). Kettenmerges erscheinen als mehrere
    /// Einträge mit demselben Überlebenden. Trägt auch <c>Healing.CoplanarUnion</c>s Vereinigungen --
    /// aus Sicht der Heilungsdokumentation ist eine Winding-Vereinigung dieselbe Aktion wie ein
    /// regulärer Nachbar-Merge (Flächen absorbiert, eine überlebt), nur mit anderem Auslöser.</summary>
    public readonly List<(int SurvivorSourceIndex, int AbsorbedSourceIndex)> SurfaceMerges = [];

    /// <summary>
    /// Ausnahme: nicht-planare Wall vor CR in koplanare Patches zerlegt.
    /// (SourceSurfaceIndex global, Patch-Anzahl inkl. Survivor, max. Residuum in Metern).
    /// → Export <c>RE_S_WALL_PLANE_SPLIT</c>.
    /// </summary>
    public readonly List<(int SourceSurfaceIndex, int PatchCount, double MaxResidualMeters)> WallPlaneSplits = [];

    /// <summary>Anzahl durchstoßender Anbauten, die per Dachschnitt in den Träger gemerged wurden.</summary>
    public int EmbeddedAppendagesMerged;

    /// <summary>Anzahl volumetrisch vollständig im Träger liegender Anbau-Solids, die entfernt wurden.</summary>
    public int EmbeddedAppendagesRemoved;
}

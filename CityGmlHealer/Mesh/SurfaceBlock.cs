using CityGmlElements.Elements;

using CityGmlGeometry.Planes;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Beschreibt den Dreiecksbereich einer einzelnen Fläche innerhalb der gemeinsamen,
/// solid-weiten Arrays von <see cref="SolidMesh"/>. Es gibt keine pro-Fläche-Kopie der Topologie
/// mehr (das war das nie fertiggestellte Muster des Vorgängerprojekts) -- dieser Block IST die
/// Fläche, direkt im gemeinsamen Speicher.
/// </summary>
public sealed class SurfaceBlock
{
    /// <summary>Index in <see cref="SolidMesh.Blocks"/> -- identisch mit dem Wert, der in <see cref="SolidMesh.TriSurface"/> für die Dreiecke dieser Fläche steht. NICHT identisch mit dem ursprünglichen CityGML-Flächenindex, siehe <see cref="SourceSurfaceIndex"/>.</summary>
    public required int Index;

    /// <summary>Index dieser Fläche in <c>BuildingPart.Surfaces</c>, oder <c>-1</c> für eine synthetische, beim Lochschließen (<c>HoleClosing</c>) neu entstandene Fläche ohne CityGML-Ursprung.</summary>
    public required int SourceSurfaceIndex;

    /// <summary>
    /// Gecachte Kopie des Flächentyps -- vermeidet die Indirektion über <c>BuildingPart.Surfaces[SourceSurfaceIndex]</c>
    /// (die für synthetische Löcher ohnehin ins Leere liefe). Eine per <c>HoleClosing</c> neu
    /// geschlossene Fläche bekommt <see cref="SurfaceType.None"/>: sie ist ihrer Ebenenart nach immer
    /// <c>General</c>, darf aber beim Merge mit JEDEM Nachbarn verschmelzen (nicht nur gleichartigen) --
    /// sie fällt dabei immer selbst weg und der überlebende Nachbar behält seinen eigenen Typ
    /// (Nutzer-Vorgabe).
    /// </summary>
    public required SurfaceType SurfaceType;

    /// <summary>
    /// NUR informativ (z. B. für Logging) -- KEINE verlässliche Aussage darüber, welche Dreiecke zu
    /// dieser Fläche gehören. <see cref="SolidMesh.AllocateTriangle"/> recycelt gelöschte Dreiecks-
    /// Slots MESH-WEIT (nicht auf die aktuelle Sitzung beschränkt) -- ein von Fläche A gelöschter,
    /// aber innerhalb ihrer eigenen Sitzung nicht wiederverwendeter Slot kann später von Fläche B
    /// übernommen werden und liegt dann numerisch INNERHALB von A's [Start,Start+Count)-Bereich, ohne
    /// A zu gehören. Die tatsächliche, verlässliche Zugehörigkeit steht ausschließlich in
    /// <see cref="TriangleIndices"/> (von <see cref="SolidMesh"/> bei jeder Allokation/Löschung
    /// gepflegt) bzw. <see cref="SolidMesh.TriSurface"/>.
    /// </summary>
    public required int Start;
    public int Count;

    /// <summary>
    /// Die tatsächlichen, verlässlichen Dreiecks-Slot-Indizes dieser Fläche -- von
    /// <see cref="SolidMesh.AllocateTriangle"/>/<see cref="SolidMesh.DeleteTriangle"/> laufend gepflegt,
    /// unabhängig davon, wo im gemeinsamen Array diese Slots liegen (siehe <see cref="Start"/>-Doku,
    /// warum ein reiner Zahlenbereich dafür NICHT ausreicht).
    /// </summary>
    public readonly List<int> TriangleIndices = [];

    public required Plane Plane;

    /// <summary>Flächenspezifische Realisation eines virtuellen Vertex in BuildingPart.Points.</summary>
    public readonly Dictionary<int, int> OriginalPointOfVertex = [];

    /// <summary>
    /// Ein Eintrag je Randring dieser Fläche: [0] = Außenring, [1..] = Lochringe. Jeder Wert ist der
    /// Index EINER fixierten Halbkante auf diesem Ring (Dreieck*3+Ecke, erste beim Einfügen des Rings
    /// gefundene) -- von dort aus ist der gesamte Ring über die Fixed-Kanten-Kette ablaufbar (siehe
    /// <c>Stitching</c>). Bewusst NICHT als Ghost-Twin-Walk gedacht: unmittelbar nach dem Einfügen
    /// gibt es noch keine verlässliche Ghost-Klassifikation je Ring (Löcher/konkave Bereiche sehen für
    /// die rohe, noch unclassifizierte Delaunay-Triangulation wie normale reale Dreiecke aus -- das
    /// löst erst eine spätere Winding-Number-Klassifikation beim Export). Je Ring einzeln gehalten
    /// (nicht als ein gemeinsamer Pool), damit ein teilweise gestitchter Lochring nicht mit einem
    /// komplett offenen zweiten Lochring derselben Fläche verwechselt werden kann.
    /// </summary>
    public readonly List<int> BoundaryRingStarts = [];

    /// <summary>Ob diese Fläche nach dem Stitching vollständig mit Nachbarn verknüpft ist (kein offener Randring mehr) -- reine Bequemlichkeits-Kennzahl, kein Ersatz für den echten Randring-Walk.</summary>
    public bool FullyStitched;

    /// <summary>
    /// Von <c>Stitching</c> vergeben: welchem der (potenziell mehreren) Solids in diesem BuildingPart
    /// diese Fläche angehört -- ein BuildingPart kann in mehrere, sich höchstens an einzelnen Kanten
    /// berührende Solids zerfallen (z. B. Haupthaus + Anbau), siehe <c>Stitching</c>-Typ-Doku.
    /// <see cref="CityGmlHealer.Export.SurfaceExport"/> gruppiert danach in mehrere Ausgabe-
    /// <c>BuildingPart</c>s. -1 = noch nicht zugewiesen (vor Stitching).
    /// </summary>
    public int ComponentId = -1;
}

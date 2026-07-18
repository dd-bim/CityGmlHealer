using CityGmlElements.Elements;

using CityGmlGeometry.Planes;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Unveränderliche Fit-Stichprobe EINER ursprünglichen oder synthetischen Teil-Surface. Original-
/// Indizes adressieren BuildingPart.Points; Vertices adressieren virtuelle/generated Mesh-Vertices.
/// Die Trennung bleibt über Ketten-Merges erhalten, damit Outlier je Teil-Surface geprüft werden.
/// Gruppen mit insgesamt drei Fit-Punkten sind Dreiecke und erlauben beim Merge keinen Outlier.
/// </summary>
public sealed record PlaneFitGroup(int[] OriginalPointIndices, int[] Vertices);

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
    /// Index des ursprünglichen <c>BuildingPart</c>s in <c>Building.BuildingParts</c>, aus dem diese
    /// Fläche stammt, oder <c>-1</c> für eine synthetische (Lochschluss-)Fläche ohne CityGML-Ursprung.
    /// Dient ausschließlich als lokales Tie-Break-Kriterium in
    /// <c>CityGmlHealer.Healing.Stitching.TryResolveGroupPairing</c>, wenn eine geometrische
    /// Randkante mehrere gültige Nachbarn hat (typisch: eine je Solid komplett duplizierte
    /// Trennwand) -- KEINE Aussage über Solid-Zugehörigkeit (die bleibt ausschließlich Ergebnis der
    /// Stitching-BFS, ein einzelner BuildingPart kann weiterhin aus mehreren Solids bestehen).
    /// </summary>
    public int OriginBuildingPartIndex = -1;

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

    public readonly List<PlaneFitGroup> PlaneFitGroups = [];

    /// <summary>
    /// Die urspruengliche Blockebene ist fuer die finale Koordinate nicht mehr verbindlich. Bei
    /// bereits dreieckigen Polygonen genuegt diese Markierung; groessere Polygone setzen zusaetzlich
    /// <see cref="ExportAsTriangles"/>.
    /// </summary>
    public bool PlaneConstraintRelaxed;

    /// <summary>
    /// Exportiert jedes reale CDT-Dreieck als eigenes Polygon innerhalb derselben semantischen
    /// CityGML-Surface. Surface-ID, Typ und Attribute bleiben dabei erhalten.
    /// </summary>
    public bool ExportAsTriangles;

    /// <summary>
    /// Nur für synthetische Lochschluss-Blöcke (<see cref="SourceSurfaceIndex"/> &lt; 0) relevant:
    /// entstand dieser Block über den Ear-Clipping-Fallback statt über eine gemeinsame Ebene?
    /// Wird von <c>HoleClosing.TryFillHole</c> gesetzt und beim Export in die
    /// Heilungsdokumentation (<c>RE_S_HOLE_FILLED</c>, Parameter <c>method</c>) übernommen.
    /// </summary>
    public bool HoleFilledViaEarClip;

    /// <summary>
    /// Von <c>InitialGeometry.TryFitPlane</c> gesetzt: die Ursprungs-Surface war als
    /// <see cref="CityGmlElements.Elements.SurfaceType.Roof"/> getaggt, ihre Ebene ist aber tatsächlich
    /// vertikal (per <c>PlaneFit.TryVertical</c> bestätigt) -- <see cref="SurfaceType"/> trägt bereits
    /// den korrigierten Wert <see cref="CityGmlElements.Elements.SurfaceType.Wall"/>, dieses Flag
    /// dient nur der Heilungsdokumentation (<c>RE_S_SURFACE_TYPE_RECLASSIFIED</c>) beim Export.
    /// </summary>
    public bool ReclassifiedFromRoof;

    /// <summary>
    /// Kompatible Gesamtsicht aller klassifizierten Surface-Ränder: zuerst Exterior-, danach
    /// Interior-Ringe. Jeder Wert adressiert EINE fixierte Halbkante auf der realen Seite der
    /// Real↔Ghost-Grenze (Dreieck*3+gegenüberliegende Ecke). Die semantisch eindeutigen Quellen sind
    /// <see cref="ExteriorBoundaryRingStarts"/> und <see cref="InteriorBoundaryRingStarts"/>;
    /// Fixed-Flags allein sind nur noch die dauerhafte topologische Markierung dieser Ränder.
    /// </summary>
    public readonly List<int> BoundaryRingStarts = [];

    /// <summary>Teilmenge von <see cref="BoundaryRingStarts"/>: äußere Ränder der Polygone.</summary>
    public readonly List<int> ExteriorBoundaryRingStarts = [];

    /// <summary>Teilmenge von <see cref="BoundaryRingStarts"/>: Ränder echter Polygonlöcher.</summary>
    public readonly List<int> InteriorBoundaryRingStarts = [];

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

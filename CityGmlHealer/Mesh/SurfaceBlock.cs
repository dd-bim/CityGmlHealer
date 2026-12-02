using CityGmlElements.Elements;

using CityGmlGeometry.Planes;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Unveränderliche Fit-Stichprobe EINER ursprünglichen oder synthetischen Teil-Surface. Original-
/// Indizes adressieren BuildingPart.Points; Vertices adressieren virtuelle/generated Mesh-Vertices.
/// Die Trennung bleibt über Ketten-Merges erhalten, damit Outlier je Teil-Surface geprüft werden.
/// Gruppen mit insgesamt drei Fit-Punkten sind Dreiecke und erlauben beim Merge keinen Outlier.
/// </summary>
public sealed record PlaneFitGroup(PointIndex[] OriginalPointIndices, VertexId[] Vertices);

/// <summary>
/// Beschreibt den Dreiecksbereich einer einzelnen Fläche innerhalb der gemeinsamen,
/// solid-weiten Arrays von <see cref="SolidMesh"/>. Es gibt keine pro-Fläche-Kopie der Topologie
/// mehr (das war das nie fertiggestellte Muster des Vorgängerprojekts) -- dieser Block IST die
/// Fläche, direkt im gemeinsamen Speicher.
/// </summary>
public sealed class SurfaceBlock
{
    /// <summary>Index in <see cref="SolidMesh.Blocks"/> -- identisch mit dem Wert, der in <see cref="SolidMesh.TriSurface"/> für die Dreiecke dieser Fläche steht. NICHT identisch mit dem ursprünglichen CityGML-Flächenindex, siehe <see cref="SourceSurfaceIndex"/>.</summary>
    public required BlockId Index;

    /// <summary>Index dieser Fläche in <c>BuildingPart.Surfaces</c>, oder <c>-1</c> für eine synthetische, beim Lochschließen (<c>HoleClosing</c>) neu entstandene Fläche ohne CityGML-Ursprung. Bewusst roher <c>int</c>: adressiert einen Building-weiten CityGML-Flächenindex, eine vom Mesh unabhängige Domäne (siehe <c>Building.BuildingPartSurfaceOffsets</c>), keine der fünf Mesh-Identitäten.</summary>
    public required int SourceSurfaceIndex;

    /// <summary>
    /// Index des ursprünglichen <c>BuildingPart</c>s in <c>Building.BuildingParts</c>, aus dem diese
    /// Fläche stammt, oder <c>-1</c> für eine synthetische (Lochschluss-)Fläche ohne CityGML-Ursprung.
    /// Dient ausschließlich als lokales Tie-Break-Kriterium in
    /// <c>CityGmlHealer.Healing.Stitching.TryResolveGroupPairing</c>, wenn eine geometrische
    /// Randkante mehrere gültige Nachbarn hat (typisch: eine je Solid komplett duplizierte
    /// Trennwand) -- KEINE Aussage über Solid-Zugehörigkeit (die bleibt ausschließlich Ergebnis der
    /// Stitching-BFS, ein einzelner BuildingPart kann weiterhin aus mehreren Solids bestehen).
    /// Ebenfalls roher <c>int</c> -- eine Building-weite BuildingPart-Domäne, kein Mesh-Identitätstyp.
    /// </summary>
    public int OriginBuildingPartIndex = -1;

    /// <summary>Index der ursprünglichen Geometrie innerhalb von <c>Surface.Geometries</c>, oder <c>-1</c> für synthetische Blöcke.</summary>
    public int SourceGeometryIndex = -1;

    /// <summary>Index der ursprünglichen PosList innerhalb der Geometrie, oder <c>-1</c> für klassische Polygon-Geometrien und synthetische Blöcke.</summary>
    public int SourcePosListIndex = -1;

    /// <summary>
    /// Gecachte Kopie des Flächentyps -- vermeidet die Indirektion über <c>BuildingPart.Surfaces[SourceSurfaceIndex]</c>
    /// (die für synthetische Löcher ohnehin ins Leere liefe). <c>HoleClosing</c> setzt den Typ domänen-
    /// abgeleitet (Wall/Ground/Roof wenn der Lochrand das hergibt, sonst <see cref="SurfaceType.None"/>).
    /// <see cref="SurfaceType.None"/> darf beim Merge mit JEDEM Nachbarn verschmelzen und fällt dabei
    /// selbst weg; semantische Fills mergen nur typgleich und weichen als Synthetics vor Original-IDs.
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
    public required TriangleId Start;
    public int Count;

    /// <summary>
    /// Die tatsächlichen, verlässlichen Dreiecks-Slot-Indizes dieser Fläche -- von
    /// <see cref="SolidMesh.AllocateTriangle"/>/<see cref="SolidMesh.DeleteTriangle"/> laufend gepflegt,
    /// unabhängig davon, wo im gemeinsamen Array diese Slots liegen (siehe <see cref="Start"/>-Doku,
    /// warum ein reiner Zahlenbereich dafür NICHT ausreicht).
    /// </summary>
    public readonly List<TriangleId> TriangleIndices = [];

    public required Plane Plane;

    /// <summary>Flächenspezifische Realisation eines virtuellen Vertex in BuildingPart.Points.</summary>
    public readonly Dictionary<VertexId, PointIndex> OriginalPointOfVertex = [];

    public readonly List<PlaneFitGroup> PlaneFitGroups = [];

    /// <summary>
    /// Die urspruengliche Blockebene ist fuer die finale Koordinate nicht mehr verbindlich.
    /// Nur Roof/None (nicht Wall/Ground). Dreieckige Bloecke brauchen kein
    /// <see cref="ExportAsTriangles"/>; groessere setzen es fuer TIN-Export.
    /// </summary>
    public bool PlaneConstraintRelaxed;

    /// <summary>
    /// Export als <c>GeometryType.TriangulatedSurface</c> (ein PosList je CDT-Dreieck).
    /// Nur fuer gelockerte Roof/None — nie Wall (Vertical) oder Ground (Horizontal).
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
    /// Ausnahme: Wall wurde vor CoordinateRepair in koplanare Patches zerlegt, weil sie klar
    /// nicht-planar war (<c>BlockPlaneRefit.SplitNonPlanarWallsException</c>). Normalfall = false.
    /// Export → <c>RE_S_WALL_PLANE_SPLIT</c>.
    /// </summary>
    public bool WallPlaneSplitException;

    /// <summary>Max. Residuum (m) der Wall vor dem Ausnahme-Split; 0 wenn kein Split.</summary>
    public double WallPlaneSplitMaxResidual;

    /// <summary>
    /// Domänenmodell LOD2: Wall oft senkrechte Extrusion einer Ground-Kante (Kataster-Grundriss).
    /// Gesetzt von <c>WallGroundLinking</c>: koplanare Walls derselben Solid-Komponente teilen die
    /// laengste Ground-Naht der Fassaden-Gruppe (<see cref="ExtrusionGroundVertexA"/>–
    /// <see cref="ExtrusionGroundVertexB"/>). <see cref="VertexId.Ghost"/> = keine Zuordnung.
    /// CoordinateRepair nutzt die Kante fuer eine stabile Vertikalebene (eine pro Fassadenrichtung,
    /// nicht pro Splitter-Block).
    /// </summary>
    public VertexId ExtrusionGroundVertexA = VertexId.Ghost;

    /// <summary>Siehe <see cref="ExtrusionGroundVertexA"/>.</summary>
    public VertexId ExtrusionGroundVertexB = VertexId.Ghost;

    public bool HasExtrusionGroundEdge =>
        !ExtrusionGroundVertexA.IsGhost && !ExtrusionGroundVertexB.IsGhost
        && ExtrusionGroundVertexA != ExtrusionGroundVertexB;

    /// <summary>
    /// Optionale horizontale Traufkante Wall/Roof (gemeinsame Fixed-Kante mit naeherungsweise
    /// gleichem Z). Giebelkanten (schraeg) werden nicht gesetzt. CoordinateRepair nutzt sie als
    /// Z-Anker nur fuer Vertices auf dieser Kante — nicht fuer die ganze Wandflaeche.
    /// </summary>
    public VertexId EavesRoofVertexA = VertexId.Ghost;

    /// <summary>Siehe <see cref="EavesRoofVertexA"/>.</summary>
    public VertexId EavesRoofVertexB = VertexId.Ghost;

    public bool HasEavesRoofEdge =>
        !EavesRoofVertexA.IsGhost && !EavesRoofVertexB.IsGhost
        && EavesRoofVertexA != EavesRoofVertexB;

    /// <summary>
    /// Kompatible Gesamtsicht aller klassifizierten Surface-Ränder: zuerst Exterior-, danach
    /// Interior-Ringe. Jeder Wert adressiert EINE fixierte Halbkante auf der realen Seite der
    /// Real↔Ghost-Grenze (Dreieck*3+gegenüberliegende Ecke). Die semantisch eindeutigen Quellen sind
    /// <see cref="ExteriorBoundaryRingStarts"/> und <see cref="InteriorBoundaryRingStarts"/>;
    /// Fixed-Flags allein sind nur noch die dauerhafte topologische Markierung dieser Ränder.
    /// </summary>
    public readonly List<HalfEdgeId> BoundaryRingStarts = [];

    /// <summary>Teilmenge von <see cref="BoundaryRingStarts"/>: äußere Ränder der Polygone.</summary>
    public readonly List<HalfEdgeId> ExteriorBoundaryRingStarts = [];

    /// <summary>Teilmenge von <see cref="BoundaryRingStarts"/>: Ränder echter Polygonlöcher.</summary>
    public readonly List<HalfEdgeId> InteriorBoundaryRingStarts = [];

    /// <summary>Ob diese Fläche nach dem Stitching vollständig mit Nachbarn verknüpft ist (kein offener Randring mehr) -- reine Bequemlichkeits-Kennzahl, kein Ersatz für den echten Randring-Walk.</summary>
    public bool FullyStitched;

    /// <summary>
    /// Von <c>Stitching</c> vergeben: welchem der (potenziell mehreren) Solids in diesem BuildingPart
    /// diese Fläche angehört -- ein BuildingPart kann in mehrere, sich höchstens an einzelnen Kanten
    /// berührende Solids zerfallen (z. B. Haupthaus + Anbau), siehe <c>Stitching</c>-Typ-Doku.
    /// <see cref="CityGmlHealer.Export.SurfaceExport"/> gruppiert danach in mehrere Ausgabe-
    /// <c>BuildingPart</c>s. -1 = noch nicht zugewiesen (vor Stitching). Bewusst roher <c>int</c>,
    /// keiner der fünf Mesh-Identitätstypen (eine eigene <c>ComponentId</c>-Typisierung ist ein
    /// naheliegender, aber separater Folgeschritt).
    /// </summary>
    public int ComponentId = -1;
}

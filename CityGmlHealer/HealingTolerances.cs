using CityGmlGeometry;

namespace CityGmlHealer;

/// <summary>
/// Alle aus <see cref="Precision"/> ABGELEITETEN Toleranzen der Heilungspipeline an einer Stelle.
///
/// <b>Warum:</b> <see cref="Precision"/> selbst bündelt nur die drei Eingangsgrößen (Decimals,
/// PointThreshold, PlaneThreshold). Jede daraus abgeleitete, fachlich begründete Schwelle steht
/// ausschließlich hier statt als lokaler <c>private const</c>/Inline-Ausdruck in der jeweiligen
/// Phase -- verstreut hätte das zwei Folgen: (1) die Frage „welche Schwelle hängt WIE an
/// PlaneThreshold?" wäre nur durch Durchsuchen des gesamten Healing-Kerns zu beantworten, was
/// jeden Tuning-Lauf für einen neuen Datensatz erschwert; (2) mehrfach ausgeschriebene Formeln
/// driften auseinander -- besonders heikel bei der EXPORT-PLANARITÄTSTOLERANZ
/// (<see cref="ExportPlanarity(double)"/>), der sicherheitskritischen Zahl hinter
/// Solid-Validierungs-Invariante 3.
///
/// <b>Bewusst reine Funktionen statt eines vorberechneten Profil-Objekts:</b> mehrere Aufrufstellen
/// liegen in heißen Schleifen (z. B. <c>CoordinateRepair.BuildCompactedEquations</c> läuft je Vertex).
/// Ein Objekt, das ALLE Schwellen vorberechnet, würde dort mehr Arbeit leisten als der einzelne
/// Ausdruck an der Aufrufstelle; so kostet jede Aufrufstelle genau ihre eigene Formel.
/// </summary>
internal static class HealingTolerances
{
    /// <summary>
    /// Maximal zulässiger Punktabstand zur Flächenebene beim Export (Solid-Validierungs-Invariante 3).
    /// Herleitung: nach dem Raster-Snap liegt jede Koordinate auf dem <c>Decimals</c>-Gitter; der
    /// größtmögliche Rundungsfehler eines Punktes ist die halbe Raumdiagonale einer Gitterzelle,
    /// also <c>sqrt(3)/2 * Zellenkante</c>. Eine Fläche, deren Punkte allesamt innerhalb dieser
    /// Schranke um eine gemeinsame Ebene liegen, ist damit nachweislich nur durch die Rundung selbst
    /// unplanar -- alles darüber ist ein echter Geometriefehler.
    /// </summary>
    public static double ExportPlanarity(double decimalsThreshold)
        => Math.Sqrt(3.0) / 2.0 * decimalsThreshold;

    /// <inheritdoc cref="ExportPlanarity(double)"/>
    public static double ExportPlanarity(in Precision precision)
        => ExportPlanarity(precision.DecimalsThreshold);

    /// <summary>
    /// Toleranz für die strukturellen Wand-Verknüpfungen (<c>WallGroundLinking</c>): Zuweisung einer
    /// gemeinsamen Extrusionskante an eine Fassaden-Gruppe sowie Traufkanten-Erkennung. Mindestens
    /// zwei Rasterschritte, damit reine Rundung nie eine gültige Verknüpfung verhindert; ansonsten
    /// die reguläre Ebenentoleranz.
    /// </summary>
    public static double StructuralLink(in Precision precision)
        => Math.Max(precision.PlaneThreshold, 2.0 * precision.DecimalsThreshold);

    /// <summary>
    /// Obergrenze, bis zu der mehrere annähernd parallele Wandebenen derselben Solid-Komponente auf
    /// EINE kanonische Vertikalebene vereinheitlicht werden (<c>BlockPlaneRefit</c>). Bewusst auf
    /// 1–3 cm begrenzt: die <c>PointThreshold</c>-Dedup kann größere Versätze erzeugen, die wir
    /// NICHT gewaltsam glattziehen (fail-closed, dann lieber ein SolidValidation-Befund).
    /// </summary>
    public static double WallUnifyMaxResidual(in Precision precision)
        => Math.Clamp(precision.PlaneThreshold, 0.01, 0.03);

    /// <summary>
    /// Max. Punktabstand zur Joint-Vertikalebene vor einem Wall-Wall-Merge. Deutlich enger als
    /// <see cref="Precision.PlaneThreshold"/>: ein Merge mit cm-Versatz erzeugt export-seitig ein
    /// nicht mehr planares Polygon (TestKlein g4s/iMM: <c>RE_S_MERGED</c> →
    /// <c>solid-surface-not-planar</c>). ~4× Export-Toleranz lässt Spielraum für den
    /// CR-Mehrebenen-Snap, gedeckelt bei 4 mm und höchstens der halben Ebenentoleranz.
    /// </summary>
    public static double WallMergeMaxResidual(in Precision precision)
        => Math.Max(
            4.0 * ExportPlanarity(in precision),
            Math.Min(precision.PlaneThreshold * 0.5, 0.004));

    /// <summary>Ab welchem Restfehler ein frisch gefitteter Blockebenen-Kandidat als unbrauchbar
    /// gilt und <c>BlockPlaneRefit</c> auf den Außenring-Fit ausweicht.</summary>
    public static double BlockRefitMaxAcceptable(in Precision precision)
        => Math.Max(precision.PlaneThreshold * 10.0, 0.05);

    /// <summary>
    /// Ab welchem maximalen Punktabstand eine Wand als klar nicht-planar gilt und der
    /// AUSNAHME-Pfad „Wall in koplanare Patches zerlegen" überhaupt erwogen wird
    /// (<c>BlockPlaneRefit.SplitNonPlanarWallsException</c>). Deutlich über normalem Fit-Rauschen --
    /// der Split ist die dokumentierte Ausnahme, nicht die Regel.
    /// </summary>
    public static double WallSplitMinResidual(in Precision precision)
        => Math.Max(0.08, precision.PlaneThreshold * 8.0);

    /// <summary>Maximaler Ebenen-Abstand, bis zu dem zwei Wanddreiecke beim Ausnahme-Split noch
    /// derselben koplanaren Patch-Gruppe zugeschlagen werden.</summary>
    public static double WallSplitCoplanarDistance(in Precision precision)
        => Math.Max(precision.PlaneThreshold * 4.0, 0.04);

    /// <summary>
    /// Ab welchem Residuum am Search-Punkt eine anliegende Ebene NICHT mehr als echter Zwang eines
    /// Vertex gilt (gebogene Wall-Patches / T-Junctions). Bewusst grob im Dezimeter-Bereich, damit
    /// nur meter-weite Fehl-Inzidenzen entfallen und nicht mm-Rauschen. Gilt ausdrücklich nur für
    /// Roof/None -- bei Wall/Ground ist die topologische Inzidenz verbindlich.
    /// </summary>
    public static double CoordinateMaxIncidentResidual(in Precision precision)
        => Math.Max(0.12, precision.PointThreshold * 3.0);

    /// <summary>
    /// Ab welchem Residuum eine Fit-Wall, die fast parallel zu einer Extrusionsebene liegt, zugunsten
    /// dieser Extrusion verworfen wird. Bewusst erst bei GROSSEM Residuum, sonst würden leicht
    /// versetzte Fit-Walls an Extrusions-Ecken still entfallen und ihr Export-Polygon cm-unplanar.
    /// </summary>
    public static double CoordinateDropFitWallResidual(in Precision precision)
        => Math.Max(0.05, precision.PlaneThreshold * 2.0);

    /// <summary>Maximale Schwankung der gemessenen Dachstichhöhen unter dem Anbau-Footprint, bis zu
    /// der die Schnittlinie beim <c>embedded-appendage</c>-Merge (Fall A) noch als quasi-eben gilt.</summary>
    public static double AppendageMaxCutHeightRange(in Precision precision)
        => Math.Max(0.15, precision.PlaneThreshold * 4.0);
}

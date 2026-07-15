namespace CityGmlGeometry.Planes;

/// <summary>
/// Bestimmt nur noch, WIE eine <see cref="Plane"/> gefittet wird (<see cref="PlaneFit"/>) --
/// die Achsformel selbst (<c>AxisY = Normal × AxisX</c>) ist für alle drei Arten identisch und
/// lebt an genau einer Stelle (<see cref="Plane"/>-Konstruktor).
/// </summary>
public enum PlaneKind
{
    /// <summary>Boden-/Geländeflächen: Normale fix (0,0,-1), nur die Höhe wird gefittet.</summary>
    Horizontal,

    /// <summary>Wände: Normale liegt in der XY-Ebene, AxisY ergibt sich dadurch automatisch als Welt-Z.</summary>
    Vertical,

    /// <summary>Dächer/freie Flächen: volles 3D-Ebenen-Fitting.</summary>
    General,
}

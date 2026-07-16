namespace CityGmlElements.Elements;

/// <summary>
/// Identifies the shape of a <see cref="SurfaceGeometry"/>. Offen für spätere Erweiterungen (z. B.
/// CompositeSurface) -- deshalb ein eigenständiger Enum-Typ statt eines bool-Flags.
/// </summary>
public enum GeometryType
{
    /// <summary>Klassisches Polygon: <see cref="SurfaceGeometry.PosLists"/>[0] ist der Außenring, danach folgen Löcher.</summary>
    Polygon,

    /// <summary>TriangulatedSurface: jeder Eintrag in <see cref="SurfaceGeometry.PosLists"/> ist ein unabhängiges Dreieck ohne Außen-/Loch-Hierarchie.</summary>
    TriangulatedSurface,
}

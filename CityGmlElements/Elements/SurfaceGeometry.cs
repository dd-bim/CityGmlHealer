using CityGmlElements.Quality;

namespace CityGmlElements.Elements;

/// <summary>
/// Die EINE Geometrie einer <see cref="Surface"/> -- reale CityGML-Daten enthalten nie mehr als ein
/// Polygon je Surface, und Solid-Validierungs-Invariante 4 (siehe README.md, "Designziele") verlangt ohnehin, dass
/// jede Ausgabe-Surface nur eine einzige zusammenhängende Komponente enthält. Ersetzt das frühere
/// <c>Polygon[]</c>-Array.
/// </summary>
/// <param name="GmlId">gml:id der Geometrie (ursprünglich die Polygon-Id, bleibt als eigene Id neben
/// <see cref="Surface.GmlId"/> erhalten).</param>
/// <param name="GeometryType">
/// <see cref="Elements.GeometryType.Polygon"/>: <see cref="PosLists"/> ist ein klassisches Polygon
/// (Außenring, danach Löcher).
/// <see cref="Elements.GeometryType.TriangulatedSurface"/>: <see cref="PosLists"/> ist eine
/// TriangulatedSurface -- jeder Eintrag ist ein unabhängiges Dreieck (3 Punkte, geschlossen), ohne
/// Außen-/Loch-Hierarchie. Spart bei gelockerten, nicht mehr planaren Surfaces massiv Ausgabegröße
/// gegenüber einem Polygon je Dreieck.
/// </param>
public sealed record SurfaceGeometry(string GmlId, QualityResult Quality, GeometryType GeometryType,
    PosList[] PosLists);

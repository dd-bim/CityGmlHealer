using CityGmlElements.Quality;

using System.Runtime.Intrinsics;

namespace CityGmlElements.Elements;

/// <summary>
/// <see cref="Anchor"/>/<see cref="Min"/>/<see cref="Max"/>/<see cref="Points"/>/
/// <see cref="BuildingPartPointOffsets"/> spiegeln ausschließlich den EINGELESENEN Zustand wider:
/// <see cref="Points"/> ist das eine physische Backing-Array, aus dem jedes <see cref="BuildingPart"/>
/// nur noch eine <c>ReadOnlyMemory</c>-Sicht (Bereich <c>[BuildingPartPointOffsets[i],
/// BuildingPartPointOffsets[i + 1])</c>) referenziert -- kein Duplikat. Alle Teile eines Buildings
/// teilen so denselben, auf <see cref="Precision.Decimals"/> gerundeten Anchor. Nach dem Healen
/// ersetzt der Aufrufer <see cref="BuildingParts"/> per <c>with</c>-Ausdruck; diese vier Felder werden
/// dabei NICHT nachgeführt und gelten danach nicht mehr als aktuell (nichts liest sie zu diesem
/// Zeitpunkt -- <c>WriteSqlite</c> arbeitet ausschließlich über <see cref="BuildingPart.Anchor"/>/
/// <see cref="BuildingPart.Points"/>).
/// </summary>
public sealed record Building(string GmlId, Dictionary<string, string> Attributes,
    QualityResult Quality, Vector256<double> Anchor, Vector256<double> Min, Vector256<double> Max,
    Vector256<double>[] Points, int[] BuildingPartPointOffsets, BuildingPart[] BuildingParts)
{
    public bool IsValid => Quality.IsValid;
    public string Log => Quality.ToLogString();

    /// <summary>
    /// Prefix-Summe der Flächenzahlen je Teil (Länge = <see cref="BuildingParts"/>.Length + 1,
    /// <c>[0] == 0</c>) -- NICHT persistiert wie <see cref="BuildingPartPointOffsets"/>, da sich
    /// Flächenzahlen zwischen Lesen und Heilen nie ändern (anders als Punkte, die durch die Heilung
    /// verschoben/neu erzeugt werden). Ordnet Fläche <c>localIndex</c> von
    /// <c>BuildingParts[partIndex]</c> den GLOBALEN, Building-weiten Index
    /// <c>Offsets[partIndex] + localIndex</c> zu; siehe <see cref="TryResolveSurface"/> für die
    /// Rückrichtung.
    /// </summary>
    public int[] BuildingPartSurfaceOffsets()
    {
        var offsets = new int[BuildingParts.Length + 1];
        for (int i = 0; i < BuildingParts.Length; i++)
            offsets[i + 1] = offsets[i] + BuildingParts[i].Surfaces.Length;
        return offsets;
    }

    /// <summary>
    /// Löst einen über <see cref="BuildingPartSurfaceOffsets"/> gebildeten globalen Flächenindex
    /// zurück in Teil-Index und lokalen Flächenindex auf.
    /// </summary>
    public static bool TryResolveSurface(int[] surfaceOffsets, int globalSurfaceIndex,
        out int partIndex, out int localSurfaceIndex)
    {
        for (int i = 0; i < surfaceOffsets.Length - 1; i++)
        {
            if (globalSurfaceIndex >= surfaceOffsets[i] && globalSurfaceIndex < surfaceOffsets[i + 1])
            {
                partIndex = i;
                localSurfaceIndex = globalSurfaceIndex - surfaceOffsets[i];
                return true;
            }
        }
        partIndex = -1;
        localSurfaceIndex = -1;
        return false;
    }

    /// <summary>
    /// Bündelt EIN bereits fertiges <see cref="BuildingPart"/> als eigenständiges Building. Nur für
    /// diesen Ein-Teil-Fall korrekt (Tests, Analyzer-Werkzeuge): das Teil ist bereits sein eigener
    /// Building-weiter Anchor/BoundingBox/Punktarray, es gibt nichts zu kombinieren. Für echte
    /// Mehr-Teile-Buildings baut ausschließlich <c>ReadCityGml</c> ein <see cref="Building"/> auf (dort
    /// müssen die Anker der Teile erst über <c>ApplyBuildingAnchor</c> vereinheitlicht werden).
    /// </summary>
    public static Building FromSingleBuildingPart(BuildingPart part)
        => new(part.BuildingGmlId, part.Attributes, part.Quality, part.Anchor, part.Min, part.Max,
            part.Points.ToArray(), [0, part.Points.Length], [part]);
}

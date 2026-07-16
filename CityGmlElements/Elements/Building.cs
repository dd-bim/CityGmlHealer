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
}

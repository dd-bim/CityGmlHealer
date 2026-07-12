using CityGmlGeometry;

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlHealer.Grid;

/// <summary>
/// Integer-Raster je Fläche, Grundlage für überlaufsicheres Snap-Rounding bei Kantenschnitten
/// während der Einfügung (<see cref="Healing.SurfaceIngest"/>). Die eigentlichen überlaufsicheren
/// Prädikate (<see cref="VectorExtensions.IsCCW"/>, <see cref="VectorExtensions.DeterminantSign"/>,
/// <see cref="VectorExtensions.TryGetRoundedIntersection"/> usw.) sind bereits fertige, geteilte
/// Infrastruktur in <c>CityGmlGeometry</c> -- hier geht es nur um die Skalen-Herleitung, die einzige
/// Stelle, die diese Prädikate tatsächlich für eine konkrete Fläche parametrisiert.
///
/// Bewusst PRO FLÄCHE (nicht solid-weit) -- Stitching arbeitet ausschließlich auf globalen Vertex-
/// INDIZES, nicht auf Rasterkoordinaten, eine gemeinsame Skala ist dafür nicht nötig.
///
/// Optimierung gegenüber dem Vorgänger (Lehre aus <c>plan_solid_wide_triangle_structure</c>, Stufe 1):
/// die Skala ist primär <c>10^Precision.Decimals</c> (spiegelt die tatsächliche Eingangsdaten-
/// Auflösung wider) statt "10x feiner als PointThreshold" (eine Healer-Toleranz, die mit der
/// Datenauflösung nichts zu tun hat) -- war dort byte-identisch zur alten Herleitung, aber
/// semantisch klarer, und bleibt hier gleich richtig von Anfang an.
/// </summary>
public readonly struct FixedGrid
{
    /// <summary>
    /// Maximal darstellbare Ganzzahl-Koordinate im Raster. Bewusst knapp unter
    /// <see cref="int.MaxValue"/> -- <see cref="VectorExtensions.IsCCW"/>/<see cref="VectorExtensions.DeterminantSign"/>
    /// u. a. rechnen überlauffrei in <c>long</c> bei Koordinaten in <c>[0, MaxCoordinate]</c> mit
    /// Marge. Wertebereich nicht ohne erneute Prüfung dieser Rechnung vergrößern.
    /// </summary>
    public const long MaxCoordinate = int.MaxValue - 1;

    public readonly Vector128<double> Min;
    public readonly Vector128<double> ScaleToInteger;
    public readonly Vector128<double> ScaleToDouble;

    private FixedGrid(Vector128<double> min, Vector128<double> scaleToInteger, Vector128<double> scaleToDouble)
    {
        Min = min;
        ScaleToInteger = scaleToInteger;
        ScaleToDouble = scaleToDouble;
    }

    /// <summary>
    /// Bestimmt das Raster für eine Fläche mit 2D-Bounding-Box [<paramref name="min"/>, <paramref name="max"/>]:
    /// Skala <c>10^Decimals</c>, automatisch verringert, falls die Ausdehnung sonst
    /// <see cref="MaxCoordinate"/> überschreiten würde. Ist selbst die verringerte Skala noch gröber
    /// als <see cref="Precision.PointThreshold"/>, ist die Fläche zu groß für den verfügbaren
    /// Ganzzahl-Zahlenraum bei dieser Auflösung -- liefert dann <c>false</c> statt einer unbrauchbar
    /// groben Rasterung.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool TryDetermine(in Precision precision, Vector128<double> min, Vector128<double> max, out FixedGrid grid)
    {
        double targetScale = double.Exp10(precision.Decimals);

        var size = max - min;
        double maxExtent = Math.Max(size.GetElement(0), size.GetElement(1));

        if (maxExtent * targetScale > MaxCoordinate)
        {
            targetScale = MaxCoordinate / maxExtent;

            if (targetScale < 1.0 / precision.PointThreshold)
            {
                grid = default;
                return false;
            }
        }

        var scaleToInteger = Vector128.Create(targetScale);
        var scaleToDouble = Vector128.Create(1.0 / targetScale);
        grid = new FixedGrid(min, scaleToInteger, scaleToDouble);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<long> ToGrid(Vector128<double> point2d) => point2d.ToIntegerGrid(Min, ScaleToInteger);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> ToDouble(Vector128<long> gridPoint) => gridPoint.ToGlobalDouble(Min, ScaleToDouble);
}

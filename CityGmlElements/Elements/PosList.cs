using CityGmlElements.Quality;
using CityGmlGeometry;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlElements.Elements;

/// <summary>
/// Eine einzelne Punktliste innerhalb einer <see cref="SurfaceGeometry"/> -- je nach
/// <see cref="SurfaceGeometry.GeometryType"/> ein klassischer Polygon-Ring (Außenring oder Loch) oder
/// ein unabhängiges Dreieck einer TriangulatedSurface. Deshalb bewusst NICHT mehr "LinearRing" genannt.
/// </summary>
public sealed record PosList(QualityResult Quality)
{
    /// <summary>Parst atomar: bei Fehler bleiben Punktliste und Bounding-Box unverändert.</summary>
    public static bool TryParsePosList(in Precision precision, ReadOnlySpan<char> posList,
        List<Vector256<double>> points, out string? errorCode, out bool closureAdjusted,
        ref Vector256<double> min, ref Vector256<double> max)
    {
        errorCode = null;
        closureAdjusted = false;
        posList = posList.Trim();
        int first = points.Count;
        var originalMin = min;
        var originalMax = max;
        points.EnsureCapacity(points.Count + (posList.Length / 40) + 1);

        int charIdx = 0;
        while (charIdx < posList.Length)
        {
            if (!(TryParseNextDouble(posList, ref charIdx, out double x)
                && TryParseNextDouble(posList, ref charIdx, out double y)
                && TryParseNextDouble(posList, ref charIdx, out double z)))
            {
                errorCode = QualityCodes.XmlInvalidPosList;
                Rollback(points, first, originalMin, originalMax, ref min, ref max);
                return false;
            }

            var point = Vector256.Create(x, y, z, 0.0);
            min = Vector256.Min(min, point);
            max = Vector256.Max(max, point);
            points.Add(point);
        }

        int count = points.Count - first;
        if (count < 4)
        {
            errorCode = QualityCodes.PosListTooFewPoints;
            Rollback(points, first, originalMin, originalMax, ref min, ref max);
            return false;
        }

        var difference = points[^1] - points[first];
        double lengthSquared = Vector256.Dot(difference, difference);
        if (lengthSquared > precision.PointThresholdSquared)
        {
            errorCode = QualityCodes.PosListNotClosed;
            Rollback(points, first, originalMin, originalMax, ref min, ref max);
            return false;
        }

        // Der letzte GML-Punkt wiederholt nur den topologischen Ringanfang. Liegt er innerhalb der
        // Punkttoleranz, wird ausschließlich diese Wiederholung entfernt; die erste tatsächlich
        // gespeicherte Originalkoordinate bleibt unverändert. Eine Mittelung würde BuildingPart.Points
        // bereits vor der globalen Deduplizierung zu einer künstlichen Koordinatenquelle machen.
        closureAdjusted = lengthSquared > precision.DecimalsThresholdSquared;

        points.RemoveAt(points.Count - 1);
        return true;
    }

    private static void Rollback(List<Vector256<double>> points, int first,
        Vector256<double> originalMin, Vector256<double> originalMax,
        ref Vector256<double> min, ref Vector256<double> max)
    {
        if (points.Count > first)
            points.RemoveRange(first, points.Count - first);
        min = originalMin;
        max = originalMax;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseNextDouble(ReadOnlySpan<char> span, ref int start, out double value)
    {
        while (start < span.Length && char.IsWhiteSpace(span[start])) start++;
        if (start >= span.Length) { value = 0; return false; }
        int end = start;
        while (end < span.Length && !char.IsWhiteSpace(span[end])) end++;
        bool success = double.TryParse(span[start..end], NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        start = end;
        return success;
    }
}

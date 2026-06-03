using CityGmlElements.Corrections;
using CityGmlElements.Errors;

using CityGmlGeometry;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlElements.Elements;

/// <summary>
/// Represents a linear ring and its parsed coordinates.
/// </summary>
public sealed record LinearRing(
    LinearRingError LinearRingErrors,
    LinearRingCorrection LinearRingCorrections,
    string? PosList,
    Vector256<double>[] Points)
{

    /// <summary>
    /// Parses a GML posList into a closed ring of 3D points.
    /// </summary>
    /// <param name="precision">Numeric precision settings used for tolerance checks.</param>
    /// <param name="posList">The raw GML position list.</param>
    /// <param name="points">The parsed points without the repeated closing point.</param>
    /// <param name="linearRingError">Resulting validation error state.</param>
    /// <param name="linearRingCorrection">Resulting correction flags.</param>
    /// <param name="min">Updated minimum coordinate bounds.</param>
    /// <param name="max">Updated maximum coordinate bounds.</param>
    /// <returns><c>true</c> when the ring is valid.</returns>
    public static bool ParsePosList(in Precision precision, ReadOnlySpan<char> posList, out Vector256<double>[] points,
        out LinearRingError linearRingError, out LinearRingCorrection linearRingCorrection,
        ref Vector256<double> min, ref Vector256<double> max)
    {
        linearRingCorrection = LinearRingCorrection.None;
        posList = posList.Trim();
        int charIdx = 0;
        var pointList = new List<Vector256<double>>(16);
        while (charIdx < posList.Length)
        {
            if (!(TryParseNextDouble(posList, ref charIdx, out double x)
            && TryParseNextDouble(posList, ref charIdx, out double y)
            && TryParseNextDouble(posList, ref charIdx, out double z)))
            {
                linearRingError = LinearRingError.InvalidPosList;
                points = [];
                return false;
            }
            var p = Vector256.Create(x, y, z, 0.0);
            min = Vector256.Min(min, p);
            max = Vector256.Max(max, p);
            pointList.Add(p);
        }

        if (pointList.Count < 4)
        {
            // Ein Ring muss mindestens 4 Punkte haben (inkl. Schließung)
            linearRingError = LinearRingError.TooFewPoints;
            points = [];
            return false;
        }

        var vDiff = pointList[^1] - pointList[0];
        var lengtSq = Vector256.Dot(vDiff, vDiff);
        if (lengtSq > precision.PointThresholdSquared)
        {
            // Ein Ring muss geschlossen sein.
            linearRingError = LinearRingError.NotClosed;
            points = [];
            return false;
        }
        if (lengtSq > precision.DecimalsThresholdSquared)
        {
            linearRingCorrection |= LinearRingCorrection.CoordinatesChanged;
            pointList[0] = (pointList[^1] + pointList[0]) * 0.5;
        }

        linearRingError = LinearRingError.None;
        points = [.. pointList[..^1]]; // non-closing: strip the repeated closing point
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseNextDouble(ReadOnlySpan<char> span, ref int start, out double value)
    {
        while (start < span.Length && char.IsWhiteSpace(span[start])) start++;
        if (start >= span.Length) { value = 0; return false; }

        int end = start;
        while (end < span.Length && !char.IsWhiteSpace(span[end])) end++;

        bool success = double.TryParse(span[start..end], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        start = end;
        return success;
    }

}
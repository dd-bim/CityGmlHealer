using CityGmlGeometry;

using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;

/// <summary>
/// Cleans a polygon boundary in 2D and returns the repaired vertex count.
/// </summary>
public static class PolygonPure2DCleaner
{
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool CleanPolygon2D(
        in Precision precision,
        ReadOnlySpan<Vector128<double>> source,
        Span<Vector128<double>> target,
        out int finalCount)
    {
        int originalCount = source.Length;
        if (originalCount < 3)
        {
            finalCount = 0;
            return false;
        }

        double maxDistance = precision.PointThreshold;
        double distThresholdSq = precision.PointThresholdSquared;

        Span<Vector128<double>> rawLinesA = originalCount <= 256 ? stackalloc Vector128<double>[originalCount] : new Vector128<double>[originalCount];
        Span<Vector128<double>> rawLinesB = originalCount <= 256 ? stackalloc Vector128<double>[originalCount] : new Vector128<double>[originalCount];

        int lineCount = 0;

        Vector128<double> lineStart = source[0];
        Vector128<double> lineEnd = source[0];

        for (int i = 1; i <= originalCount; i++)
        {
            var pCurrent = source[i % originalCount];

            if (GetPointToLineDistance(pCurrent, lineStart, lineEnd) <= maxDistance)
            {
                lineEnd = pCurrent;
            }
            else
            {
                if (Vector128.Dot(lineEnd - lineStart, lineEnd - lineStart) > distThresholdSq)
                {
                    rawLinesA[lineCount] = lineStart;
                    rawLinesB[lineCount] = lineEnd;
                    lineCount++;
                }

                lineStart = lineEnd;
                lineEnd = pCurrent;
            }
        }

        if (Vector128.Dot(lineEnd - lineStart, lineEnd - lineStart) > distThresholdSq)
        {
            rawLinesA[lineCount] = lineStart;
            rawLinesB[lineCount] = lineEnd;
            lineCount++;
        }

        if (lineCount < 3)
        {
            finalCount = 0;
            return false;
        }

        int targetIdx = 0;
        for (int i = 0; i < lineCount; i++)
        {
            var currentA = rawLinesA[i];
            var currentB = rawLinesB[i];

            int nextIdx = (i + 1) % lineCount;
            var nextA = rawLinesA[nextIdx];
            var nextB = rawLinesB[nextIdx];

            if (TryGetLineIntersection(currentA, currentB, nextA, nextB, out var vertex))
            {
                target[targetIdx++] = vertex;
            }
            else
            {
                target[targetIdx++] = currentB;
            }
        }

        finalCount = targetIdx;
        return finalCount >= 3;
    }

    private static double GetPointToLineDistance(Vector128<double> p, Vector128<double> lineA, Vector128<double> lineB)
    {
        var v = lineB - lineA;
        double lenSq = Vector128.Dot(v, v);
        if (lenSq < 1e-20) return Vector128.Dot(p - lineA, p - lineA);

        double area = v.GetElement(0) * (p.GetElement(1) - lineA.GetElement(1)) - v.GetElement(1) * (p.GetElement(0) - lineA.GetElement(0));
        return Math.Abs(area) / Math.Sqrt(lenSq);
    }

    private static bool TryGetLineIntersection(Vector128<double> p1, Vector128<double> p2, Vector128<double> p3, Vector128<double> p4, out Vector128<double> intersection)
    {
        intersection = Vector128<double>.Zero;

        double x1 = p1.GetElement(0), y1 = p1.GetElement(1);
        double x2 = p2.GetElement(0), y2 = p2.GetElement(1);
        double x3 = p3.GetElement(0), y3 = p3.GetElement(1);
        double x4 = p4.GetElement(0), y4 = p4.GetElement(1);

        double denom = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
        if (Math.Abs(denom) < 1e-12) return false;

        double t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / denom;

        intersection = Vector128.Create(x1 + t * (x2 - x1), y1 + t * (y2 - y1));
        return true;
    }
}

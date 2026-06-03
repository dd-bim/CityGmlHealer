using CityGmlGeometry;

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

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
        ref Vector128<double> min,
        ref Vector128<double> max,
        ref bool hasValidPoints,
        out int finalCount)
    {
        int originalCount = source.Length;
        if (originalCount < 3)
        {
            finalCount = 0;
            return false;
        }

        double distThresholdSq = precision.PointThresholdSquared;

        Vector128<double>[]? pooledA = null;
        Vector128<double>[]? pooledB = null;

        Span<Vector128<double>> rawLinesA = originalCount <= 64
            ? stackalloc Vector128<double>[originalCount]
            : (pooledA = ArrayPool<Vector128<double>>.Shared.Rent(originalCount));

        Span<Vector128<double>> rawLinesB = originalCount <= 64
            ? stackalloc Vector128<double>[originalCount]
            : (pooledB = ArrayPool<Vector128<double>>.Shared.Rent(originalCount));

        try
        {
            int lineCount = 0;
            Vector128<double> lineStart = source[0];
            Vector128<double> lineEnd = source[0];

            // Initialer Zustand: lineStart == lineEnd, daher ist der Vektor Null
            Vector128<double> lineVec = Vector128<double>.Zero;
            double lenSq = 0.0;

            for (int i = 1; i <= originalCount; i++)
            {
                var pCurrent = source[i % originalCount];

                // Exakter, robuster Fallback-Check wie im Original
                bool isWithinDistance;
                if (lenSq < 1e-20)
                {
                    var diff = pCurrent - lineStart;
                    isWithinDistance = Vector128.Dot(diff, diff) <= distThresholdSq;
                }
                else
                {
                    isWithinDistance = GetPointToLineDistanceSqPure(pCurrent, lineStart, lineVec, lenSq) <= distThresholdSq;
                }

                if (isWithinDistance)
                {
                    lineEnd = pCurrent;

                    // Da lineEnd vorgerückt ist, MÜSSEN wir den Linienvektor aktualisieren,
                    // weil die Linie im nächsten Schleifendurchlauf länger geworden ist!
                    lineVec = lineEnd - lineStart;
                    lenSq = Vector128.Dot(lineVec, lineVec);
                }
                else
                {
                    // Nutzen des bereits berechneten lenSq der aktuellen Linie (ohne pCurrent)
                    if (lenSq > distThresholdSq)
                    {
                        rawLinesA[lineCount] = lineStart;
                        rawLinesB[lineCount] = lineEnd;
                        lineCount++;
                    }

                    // Übergang zum nächsten Segment
                    lineStart = lineEnd;
                    lineEnd = pCurrent;

                    // Vektor für die neue Linie initialisieren
                    lineVec = lineEnd - lineStart;
                    lenSq = Vector128.Dot(lineVec, lineVec);
                }
            }

            // Nachlauf-Check mit den echten aktuellen Werten
            var finalDelta = lineEnd - lineStart;
            if (Vector128.Dot(finalDelta, finalDelta) > distThresholdSq)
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
            Vector128<double> localMin = min;
            Vector128<double> localMax = max;

            for (int i = 0; i < lineCount; i++)
            {
                var currentA = rawLinesA[i];
                var currentB = rawLinesB[i];

                int nextIdx = (i + 1) % lineCount;
                var nextA = rawLinesA[nextIdx];
                var nextB = rawLinesB[nextIdx];

                var vertex = TryGetLineIntersectionSIMD(currentA, currentB, nextA, nextB, out var intersection)
                    ? intersection : currentB;

                target[targetIdx++] = vertex;

                localMin = Vector128.Min(localMin, vertex);
                localMax = Vector128.Max(localMax, vertex);
            }

            min = localMin;
            max = localMax;
            hasValidPoints = true;

            finalCount = targetIdx;
            return finalCount >= 3;
        }
        finally
        {
            if (pooledA != null) ArrayPool<Vector128<double>>.Shared.Return(pooledA);
            if (pooledB != null) ArrayPool<Vector128<double>>.Shared.Return(pooledB);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double GetPointToLineDistanceSqPure(Vector128<double> p, Vector128<double> lineA, Vector128<double> v, double lenSq)
    {
        var pDiff = p - lineA;
        var permP = Vector128.Shuffle(pDiff, VectorExtensions.MaskYX);
        var vecC = v * permP;

        double area = vecC.GetElement(0) - vecC.GetElement(1);
        return area * area / lenSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetLineIntersectionSIMD(Vector128<double> p1, Vector128<double> p2, Vector128<double> p3, Vector128<double> p4, out Vector128<double> intersection)
    {
        var d12 = p1 - p2;
        var d34 = p3 - p4;

        var d34Perm = Vector128.Shuffle(d34, VectorExtensions.MaskYX);
        var denomVec = d12 * d34Perm;
        double denom = denomVec.GetElement(0) - denomVec.GetElement(1);

        if (Math.Abs(denom) < 1e-12)
        {
            intersection = Vector128<double>.Zero;
            return false;
        }

        var d13 = p1 - p3;
        var tVec = d13 * d34Perm;
        double tNum = tVec.GetElement(0) - tVec.GetElement(1);
        double t = tNum / denom;

        intersection = Vector128.FusedMultiplyAdd(Vector128.Create(t), p2 - p1, p1);//  p1 + (Vector128.Create(t) * (p2 - p1));
        return true;
    }

}




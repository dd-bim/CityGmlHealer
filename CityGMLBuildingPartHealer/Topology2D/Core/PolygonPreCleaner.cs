using CityGmlGeometry;

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Bereinigt einen 2D-Polygonrand lokal, bevor er an <see cref="SurfaceCheck"/> übergeben wird:
/// fasst aufeinanderfolgende
/// Punkte, die innerhalb der Punkttoleranz auf derselben Linie liegen (Duplikate ebenso wie
/// nahezu kollineare Zwischenpunkte), zu einzelnen Liniensegmenten zusammen und bildet die
/// verbleibenden Eckpunkte über Geraden-Schnittpunkte benachbarter Segmente.
/// </summary>
public static class PolygonPure2DCleaner
{

    /// <summary>
    /// Bereinigt einen Ring: (1) läuft die Punkte im Kreis ab und fasst dabei alle Punkte, die
    /// innerhalb <see cref="Precision.PointThreshold"/> auf der aktuell wachsenden Linie liegen,
    /// zu einem Liniensegment zusammen (<paramref name="source"/>[0] ist der willkürliche
    /// Startpunkt, daher der Nachlauf-Check am Ende für die Ring-Wrap-Naht); (2) bildet aus den
    /// Schnittpunkten je zweier benachbarter Liniensegmente die finalen Eckpunkte
    /// (<see cref="TryGetLineIntersectionSIMD"/>). Aktualisiert <paramref name="min"/>/
    /// <paramref name="max"/>/<paramref name="hasValidPoints"/> als Akkumulator über mehrere
    /// aufeinanderfolgende Aufrufe (ein Aufruf pro Ring einer Surface) hinweg.
    /// </summary>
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

                if (!TryGetLineIntersectionSIMD(currentA, currentB, nextA, nextB, out var intersection))
                {
                    // Benachbarte Linien sind (nahezu) parallel/kollinear (z. B. an der Ring-Wrap-Naht,
                    // wenn der willkürliche Startpunkt eine gerade Kante künstlich in zwei Segmente
                    // aufgeteilt hat). Der "Eckpunkt" zwischen ihnen trägt keine Richtungsänderung bei
                    // und wird verworfen, statt fälschlich als eigener, redundanter Polygonpunkt
                    // (vormals currentB) übernommen zu werden. Die nächste Linie führt dieselbe
                    // Richtung fort, sodass der folgende Schnittpunkt automatisch korrekt bleibt.
                    continue;
                }

                target[targetIdx++] = intersection;

                localMin = Vector128.Min(localMin, intersection);
                localMax = Vector128.Max(localMax, intersection);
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

    /// <summary>
    /// Reine Zähl-Variante von Stufe 1 aus <see cref="CleanPolygon2D"/>: läuft die Ring-Punkte im
    /// Kreis ab, fasst alle innerhalb <see cref="Precision.PointThreshold"/> auf der wachsenden
    /// Linie liegenden Punkte zu Liniensegmenten zusammen (identische Logik inkl. Nachlauf-Check
    /// für die Ring-Wrap-Naht) und liefert <c>true</c>, wenn mindestens 3 Segmente entstehen —
    /// das Verwerfungs-Kriterium für degenerierte Sliver-Ringe. Seit dem Design-Break-Schritt 2
    /// (konformer Mesh-Ring-Feed, siehe <c>SurfaceBuilder.TryRepairSurface</c>) wird nur noch
    /// dieses Kriterium genutzt: behaltene Ringe werden verbatim übernommen (keine Punktentfernung
    /// mehr, da die die Randkonformität zwischen Nachbarflächen zerstörte), verworfene Ringe
    /// verhalten sich exakt wie ein früherer <see cref="CleanPolygon2D"/>-Fehlschlag.
    /// </summary>
    public static bool HasMinimumCorners(in Precision precision, ReadOnlySpan<Vector128<double>> source)
    {
        int originalCount = source.Length;
        if (originalCount < 3)
            return false;

        double distThresholdSq = precision.PointThresholdSquared;

        int lineCount = 0;
        Vector128<double> lineStart = source[0];
        Vector128<double> lineEnd = source[0];
        Vector128<double> lineVec = Vector128<double>.Zero;
        double lenSq = 0.0;

        for (int i = 1; i <= originalCount; i++)
        {
            var pCurrent = source[i % originalCount];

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
                lineVec = lineEnd - lineStart;
                lenSq = Vector128.Dot(lineVec, lineVec);
            }
            else
            {
                if (lenSq > distThresholdSq)
                {
                    lineCount++;
                    if (lineCount >= 3)
                        return true;
                }

                lineStart = lineEnd;
                lineEnd = pCurrent;
                lineVec = lineEnd - lineStart;
                lenSq = Vector128.Dot(lineVec, lineVec);
            }
        }

        var finalDelta = lineEnd - lineStart;
        if (Vector128.Dot(finalDelta, finalDelta) > distThresholdSq)
        {
            lineCount++;
        }

        return lineCount >= 3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>Quadrierter senkrechter Abstand von <paramref name="p"/> zur Geraden durch <paramref name="lineA"/> mit Richtungsvektor <paramref name="v"/> (<paramref name="lenSq"/> = |v|²).</summary>
    private static double GetPointToLineDistanceSqPure(Vector128<double> p, Vector128<double> lineA, Vector128<double> v, double lenSq)
    {
        var pDiff = p - lineA;
        var permP = Vector128.Shuffle(pDiff, VectorExtensions.MaskYX);
        var vecC = v * permP;

        double area = vecC.GetElement(0) - vecC.GetElement(1);
        return area * area / lenSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>Schnittpunkt der unendlichen Geraden p1-p2 und p3-p4. Liefert <c>false</c> bei (nahezu) parallelen Geraden (<c>|denom| &lt; 1e-12</c>).</summary>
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




using CityGmlGeometry;

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Bewertet einen 2D-Polygonrand, bevor er an <see cref="SurfaceCheck"/> übergeben wird: erkennt
/// degenerierte Sliver-Ringe (weniger als 3 effektive Ecken nach Kollinear-Zusammenfassung), die
/// die Triangulation als flächenlose Konturen scheitern lassen würden. Seit dem
/// Design-Break-Schritt 2 (konformer Mesh-Ring-Feed, siehe <c>SurfaceBuilder.TryRepairSurface</c>)
/// nur noch dieses Verwerfungs-Kriterium — die frühere Punktentfernung (kollineare Zwischenpunkte
/// zu Segmenten zusammenfassen, Eckpunkte über Geraden-Schnittpunkte neu bilden) zerstörte die
/// Randkonformität zwischen Nachbarflächen (unterschiedliche 2D-Projektionen) und wurde entfernt.
/// </summary>
public static class PolygonPure2DCleaner
{

    /// <summary>
    /// Läuft die Ring-Punkte im Kreis ab und fasst alle innerhalb
    /// <see cref="Precision.PointThreshold"/> auf der wachsenden Linie liegenden Punkte zu
    /// Liniensegmenten zusammen (<paramref name="source"/>[0] ist der willkürliche Startpunkt,
    /// daher der Nachlauf-Check am Ende für die Ring-Wrap-Naht) und liefert <c>true</c>, wenn
    /// mindestens 3 Segmente entstehen — das Verwerfungs-Kriterium für degenerierte Sliver-Ringe:
    /// Außenring degeneriert → Surface ungültig, Loch degeneriert → nur das Loch überspringen.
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

}




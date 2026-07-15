using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Planes;

/// <summary>
/// Fitting-Funktionen je <see cref="PlaneKind"/>. Alle drei liefern nur <c>Normal</c>/<c>Origin</c>/
/// <c>AxisX</c> -- <c>AxisY</c> entsteht ausschließlich im <see cref="Plane"/>-Konstruktor aus
/// <c>Normal × AxisX</c>, hier gibt es dafür keinen eigenen Code-Pfad mehr (siehe Typ-Doku von
/// <see cref="Plane"/>). Totale-kleinste-Quadrate-Fitting mit iterativer Outlier-Verwerfung, gleiches
/// Prinzip wie das bewährte Vorgänger-Fitting (Jacobi-Eigenwertzerlegung), hier aber ohne die
/// Drei-Klassen-Aufspaltung.
/// </summary>
public static class PlaneFit
{
    private static readonly Vector256<double> WorldX = Vector256.Create(1.0, 0.0, 0.0, 0.0);
    private static readonly Vector256<double> WorldY = Vector256.Create(0.0, 1.0, 0.0, 0.0);
    private static readonly Vector256<double> WorldZ = Vector256.Create(0.0, 0.0, 1.0, 0.0);

    /// <summary>Mindestanteil an Punkten, der nach Outlier-Verwerfung erhalten bleiben muss.</summary>
    private const double MinInlierRatio = 1.0 - 0.33333333333333337;

    // ---------------------------------------------------------------------
    // Horizontal (Ground): Normale fix (0,0,-1), nur Hoehe (Z) wird gefittet,
    // Achse fix an der Welt orientiert -- AxisY ergibt sich automatisch als -WeltY.
    // ---------------------------------------------------------------------

    public static bool TryHorizontal(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out Plane plane,
        BitSet? sourcePointIndices = null)
    {
        plane = default;
        var outliers = new BitSet();
        int count = candidateIndices.Count;

        if (count < 3)
            return false;

        var sum = Vector256<double>.Zero;
        foreach (int i in candidateIndices)
            sum += allPoints[i];

        int maxOutliers = (int)(count * (1.0 - MinInlierRatio));
        double thresholdSq = precision.PlaneThresholdSquared;

        while (count >= 3)
        {
            double meanZ = sum[2] / count;
            int worst = -1;
            double worstSq = thresholdSq;
            foreach (int i in candidateIndices)
            {
                if(outliers.IsSet(i))
                    continue;
                double d = allPoints[i][2] - meanZ;
                double dSq = d * d;
                if (dSq > worstSq)
                {
                    worstSq = dSq;
                    worst = i;
                }
            }

            if (worst < 0)
            {
                plane = Plane.Create(VectorExtensions.NegUnitZ, -meanZ, WorldX,
                    PlaneKind.Horizontal, candidateIndices, sourcePointIndices ?? candidateIndices, outliers);
                return true;
            }

            if (maxOutliers-- <= 0)
                return false;

            outliers.Set(worst);
            sum -= allPoints[worst];
            count--;
        }

        return false;
    }

    // ---------------------------------------------------------------------
    // Vertical (Wall): Normale liegt in der XY-Ebene. AxisX wird IMMER zuerst bestimmt,
    // Normal wird IMMER per derselben Formel (Normal = AxisX um -90 Grad gedreht) daraus
    // abgeleitet -- das ist die strukturelle Lehre aus dem Vorzeichenfehler des Vorgaengers
    // (dort leiteten der 3-Punkte- und der N-Punkte-Pfad Normal und AxisX UNABHAENGIG
    // voneinander her, mit am Ende widerspruechlicher Konvention).
    // ---------------------------------------------------------------------

    public static bool TryVertical(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out Plane plane,
        BitSet? sourcePointIndices = null)
    {
        plane = default;
        var outliers = new BitSet();
        int count = candidateIndices.Count;

        if (count < 3)
            return false;

        var sum = Vector256<double>.Zero;
        var sumSq = Vector256<double>.Zero;
        double sumXY = 0;
        foreach (int i in candidateIndices)
        {
            var p = allPoints[i];
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumXY = double.FusedMultiplyAdd(p[0], p[1], sumXY);
        }

        int maxOutliers = (int)(count * (1.0 - MinInlierRatio));
        double thresholdSq = precision.PlaneThresholdSquared;

        while (count >= 3)
        {
 
            if (!TryAxisXFromCovariance(count, sum, sumSq, sumXY, precision, out var axisX))
                return false;

            // Normal = AxisX um -90 Grad gedreht (x,y) -> (y,-x) -- EINZIGE Formel im gesamten Typ.
            var normal2d = Vector128.Create(axisX.GetElement(1), -axisX.GetElement(0));
            var mean2d = sum.GetLower() / count;

            int worst = -1;
            double worstSq = thresholdSq;
            foreach (int i in candidateIndices)
            {
                if(outliers.IsSet(i))
                    continue;
                double d = Vector128.Dot(allPoints[i].GetLower() - mean2d, normal2d);
                double dSq = d * d;
                if (dSq > worstSq)
                {
                    worstSq = dSq;
                    worst = i;
                }
            }

            if (worst < 0)
            {
                var normal = Vector256.Create(normal2d, Vector128<double>.Zero);
                CanonicalizeVertical(ref normal, ref axisX);
                plane = Plane.Create(normal, Vector128.Dot(normal.GetLower(), mean2d), axisX,
                    PlaneKind.Vertical, candidateIndices, sourcePointIndices ?? candidateIndices, outliers);
                return true;
            }

            if (maxOutliers-- <= 0)
                return false;

            var removed = allPoints[worst];
            outliers.Set(worst);
            sum -= removed;
            sumSq = Vector256.FusedMultiplyAdd(-removed, removed, sumSq);
            sumXY = double.FusedMultiplyAdd(-removed[0], removed[1], sumXY);
            count--;
        }

        return false;
    }

    /// <summary>
    /// AxisX = Eigenvektor der GRÖSSEREN Varianz der 2x2-XY-Kovarianz (stabilste Wandrichtung).
    /// Für genau 3 Punkte äquivalent zur Richtung der längsten der drei Kanten -- hier bewusst NICHT
    /// als Sonderfall behandelt, sondern durch dieselbe Kovarianzformel abgedeckt (3 Punkte liefern
    /// eine exakte, nicht-approximierte 2x2-Kovarianz).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryAxisXFromCovariance(
        int count, Vector256<double> sum, Vector256<double> sumSq, double sumXY,
        in Precision precision, out Vector256<double> axisX)
    {
        double invN = 1.0 / count;
        double meanX = sum[0] * invN, meanY = sum[1] * invN;
        double xx = sumSq[0] - (sum[0] * meanX);
        double yy = sumSq[1] - (sum[1] * meanY);
        double xy = sumXY - (sum[0] * meanY);

        double gap = xx - yy;
        double disc = double.Hypot(gap, 2 * xy);

        // Eigenvektor zum GROESSEREN Eigenwert (Hauptrichtung) -- ausloeschungsfreie Formel je nach
        // Vorzeichen von gap, analog zur bewaehrten Normalenformel des Vorgaengers, hier auf AxisX
        // (statt Normal) angewandt. Standardform (xx-yy+disc, 2xy) bzw. (2xy, yy-xx+disc) -- der
        // Faktor 2 vor xy ist zwingend (kein reiner Skalierungsfreiheitsgrad): ohne ihn stimmt nur das
        // VERHAELTNIS ax:ay in EINEM der beiden Faelle zufaellig, im anderen ist die Richtung um den
        // Faktor 2 verzerrt und damit schlicht falsch -- das fuehrte dazu, dass TryVertical fuer exakt
        // ebene, aber nicht 45 Grad orientierte Waende grundlos scheiterte (Scheinabweichung zur
        // falschen Normalen, von der Outlier-Verwerfung nie behebbar).
        double ax, ay;
        if (gap >= 0)
        {
            ax = gap + disc;
            ay = 2 * xy;
        }
        else
        {
            ax = 2 * xy;
            ay = disc - gap;
        }

        double length = double.Hypot(ax, ay);
        if (length < precision.PlaneThreshold * 1e-6)
        {
            axisX = default;
            return false;
        }

        axisX = Vector256.Create(ax / length, ay / length, 0.0, 0.0);
        return true;
    }

    // ---------------------------------------------------------------------
    // General (Roof/frei): volles 3D-Fitting per Jacobi-Eigenwertzerlegung der Kovarianzmatrix.
    // AxisX = Eigenvektor der groessten Varianz (stabile In-Plane-Referenzrichtung).
    // ---------------------------------------------------------------------

    public static bool TryGeneral(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out Plane plane,
        BitSet? sourcePointIndices = null)
    {
        plane = default;
        var outliers = new BitSet();
        int count = candidateIndices.Count;

        if (count < 3)
            return false;

        var sum = Vector256<double>.Zero;
        var sumSq = Vector256<double>.Zero;
        var sumCross = Vector256<double>.Zero;
        foreach (int i in candidateIndices)
        {
            var p = allPoints[i];
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumCross = Vector256.FusedMultiplyAdd(
                Vector256.Shuffle(p, VectorExtensions.MaskXXYW),
                Vector256.Shuffle(p, VectorExtensions.MaskYZZW), sumCross);
        }

        int maxOutliers = (int)(count * (1.0 - MinInlierRatio));
        double thresholdSq = precision.PlaneThresholdSquared;

        while (count >= 3)
        {
            double invN = 1.0 / count;
            var negMean = sum * (-invN);
            var mean = -negMean;

            var variances = Vector256.FusedMultiplyAdd(sum, negMean, sumSq);
            var crossMean1 = Vector256.Shuffle(sum, VectorExtensions.MaskXXYW);
            var crossMean2 = Vector256.Shuffle(negMean, VectorExtensions.MaskYZZW);
            var cross = Vector256.FusedMultiplyAdd(crossMean1, crossMean2, sumCross);

            var normal = JacobiEigen.SolveMin(
                variances[0], variances[1], variances[2], cross[0], cross[1], cross[2]);

            int worst = -1;
            double worstSq = thresholdSq;
            foreach (int i in candidateIndices)
            {
                if (outliers.IsSet(i))
                    continue;

                double d = Vector256.Dot(allPoints[i] - mean, normal);
                double dSq = d * d;
                if (dSq > worstSq)
                {
                    worstSq = dSq;
                    worst = i;
                }
            }

            if (worst < 0)
            {
                CanonicalizeGeneral(ref normal);
                plane = Plane.Create(normal, Vector256.Dot(normal, mean), normal.Perp(),
                    PlaneKind.General, candidateIndices, sourcePointIndices ?? candidateIndices, outliers);
                return true;
            }

            if (maxOutliers-- <= 0)
                return false;

            var removed = allPoints[worst];
            outliers.Set(worst);
            sum -= removed;
            sumSq = Vector256.FusedMultiplyAdd(-removed, removed, sumSq);
            sumCross = Vector256.FusedMultiplyAdd(
                Vector256.Shuffle(-removed, VectorExtensions.MaskXXYW),
                Vector256.Shuffle(removed, VectorExtensions.MaskYZZW), sumCross);
            count--;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CanonicalizeVertical(ref Vector256<double> normal, ref Vector256<double> axisX)
    {
        // Eindeutiges Vorzeichen verhindert 180-Grad-Spruenge bei minimalen Eingabeaenderungen.
        if (normal[0] < 0 || (normal[0] == 0 && normal[1] < 0))
        {
            normal = -normal;
            axisX = -axisX;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CanonicalizeGeneral(ref Vector256<double> normal)
    {
        if (normal[2] < 0 || (normal[2] == 0 &&
            (normal[1] < 0 || (normal[1] == 0 && normal[0] < 0))))
            normal = -normal;
    }

    public static bool TryMergePlanes(
        ReadOnlySpan<Vector256<double>> points,
        in Precision precision,
        in Plane p1, in Plane p2,
        PlaneKind kind,
        out Plane merged)
    {
        var union = new ulong[Math.Max(p1.FitPointIndices.Length, p2.FitPointIndices.Length)];
        BitSetS.Union(p1.FitPointIndices, p2.FitPointIndices, union);
        var candidates = new BitSet(union, BitSetS.Count(union));
        var sourceUnion = new ulong[Math.Max(p1.SourcePointIndices.Length, p2.SourcePointIndices.Length)];
        BitSetS.Union(p1.SourcePointIndices, p2.SourcePointIndices, sourceUnion);
        var sources = new BitSet(sourceUnion, BitSetS.Count(sourceUnion));
        bool result = kind switch
        {
            PlaneKind.Horizontal => TryHorizontal(in precision,points, candidates, out merged, sources),
            PlaneKind.Vertical => TryVertical(in precision, points, candidates, out merged, sources),
            _ => TryGeneral(in precision, points, candidates, out merged, sources),
        };
        if (!result)
        {
            return false;
        }
        // Der Fit hat eine kanonische Richtung; innerhalb eines bereits orientierten Solids muss
        // die zusammengefuehrte Ebene jedoch die Orientierung der primaeren Flaeche beibehalten.
        if (kind != PlaneKind.Horizontal && merged.NormalDot(p1) < 0)
            merged = merged.Flipped();
        int maxOutliers = (int)(BitSetS.Count(p1.FitPointIndices) * (1.0 - MinInlierRatio));
        BitSetS.Intersect(merged.FitOutliers, p1.FitPointIndices, union);
        if(BitSetS.Count(union) > maxOutliers)
        {
            return false;
        }
        maxOutliers = (int)(BitSetS.Count(p2.FitPointIndices) * (1.0 - MinInlierRatio));
        BitSetS.Intersect(merged.FitOutliers, p2.FitPointIndices, union);
        return BitSetS.Count(union) <= maxOutliers;
    }

}

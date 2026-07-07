using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;


public sealed class GeneralPlane : IPlane
{
    private readonly double _d;
    private readonly Vector256<double> _mean;
    private readonly Vector256<double> _axisX;
    private readonly Vector256<double> _axisY;

    private GeneralPlane(
        Vector256<double> mean,
        Vector256<double> normal,
        Vector256<double> axisX,
        Vector256<double> axisY,
        BitSet pointIndices,
        BitSet outlierIndices)
    {
        _mean = mean;
        Normal = normal;
        _axisX = axisX;
        _axisY = axisY;
        _d = Vector256.Dot(normal, mean);
        PointIndices = pointIndices;
        OutlierIndices = outlierIndices;
    }

    public Vector256<double> Normal { get; }
    public double D => _d;

    public BitSet PointIndices { get; }
    public BitSet OutlierIndices { get; }

    public double DistanceToPoint(in Vector256<double> point)
    {
        return Vector256.Dot(Normal, point) - _d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DiHedralAngleCosTo(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => Math.Abs(Normal[2]),
            VerticalPlane v => Math.Abs(Vector128.Dot(Normal.GetLower(), v._normalXY)),
            GeneralPlane g => Math.Abs(Vector256.Dot(Normal, g.Normal)),
            _ => double.NaN,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double NormalDot(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => -Normal[2],
            VerticalPlane v => Vector128.Dot(Normal.GetLower(), v._normalXY),
            GeneralPlane g => Vector256.Dot(Normal, g.Normal),
            _ => double.NaN,
        };
    }


    public IPlane Flipped()
        => new GeneralPlane(_mean, -Normal, _axisX, -_axisY, PointIndices, OutlierIndices);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToPlane(in Vector256<double> point, out double differenceSquared)
    {
        var d = point - _mean;
        double dist = Vector256.Dot(d, Normal);
        differenceSquared = dist * dist;
        return Vector256.FusedMultiplyAdd(Normal, Vector256.Create(-dist), point);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> ProjectToLocal(in Vector256<double> point3d)
    {
        var d = point3d - _mean;
        double px = Vector256.Dot(d, _axisX);
        double py = Vector256.Dot(d, _axisY);
        return Vector128.Create(px, py);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToGlobal(in Vector128<double> point2d)
    {
        var px = Vector256.Create(point2d[0]);
        var py = Vector256.Create(point2d[1]);
        return Vector256.FusedMultiplyAdd(py, _axisY,
            Vector256.FusedMultiplyAdd(px, _axisX, _mean));
    }

    // --- BitSet-basierter TryCreate/TryMerge ---

    public static bool TryCreate(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out GeneralPlane? plane)
    {
        if (candidateIndices.Count < 3)
        {
            plane = null;
            return false;
        }

        ComputeSums(allPoints, candidateIndices, out var sum, out var sumSq, out var sumCross);
        return TryCreateCore(in precision, allPoints, candidateIndices.Clone(), sum, sumSq, sumCross, out plane);
    }

    /// <summary>
    /// Fit-Kern: <paramref name="inliers"/> wird bei der Outlier-Aussteuerung mutiert und
    /// bei Erfolg direkt als <see cref="PointIndices"/> der neuen Plane übernommen.
    /// </summary>
    private static bool TryCreateCore(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet inliers,
        Vector256<double> sum,
        Vector256<double> sumSq,
        Vector256<double> sumCross,
        out GeneralPlane? plane)
    {
        int maxOutlierCount = (int)(inliers.Count * IPlane.MaxOutliersRatio);
        var outliers = new BitSet();
        Span<Vector256<double>> pts3 = stackalloc Vector256<double>[3];

        while (inliers.Count >= 3 && maxOutlierCount >= 0)
        {
            CalculatePlaneInner(inliers.Count, sum, sumSq, sumCross,
                out var mean, out var xx, out var yy, out var zz, out var xy, out var xz, out var yz);

            Vector256<double> normal, axisX, axisY;
            if (inliers.Count == 3)
            {
                // Für genau 3 Punkte: direkte Normalenberechnung
                CopyPoints(allPoints, inliers, pts3);
                if (!TryCalculatePlane(pts3, xx, yy, zz, xy, xz, yz, out normal, out axisX, out axisY))
                    break;
            }
            else
            {
                CalculatePlaneFromStats(xx, yy, zz, xy, xz, yz, out normal, out axisX, out axisY);
            }

            int outlier = FindOutlier(in precision, allPoints, inliers, mean, normal);
            if (outlier < 0)
            {
                plane = new GeneralPlane(mean, normal, axisX, axisY, inliers, outliers);
                return true;
            }

            inliers.Remove(outlier);
            outliers.Set(outlier);
            var removedPoint = allPoints[outlier];
            sum -= removedPoint;
            sumSq = Vector256.FusedMultiplyAdd(-removedPoint, removedPoint, sumSq);
            sumCross = Vector256.FusedMultiplyAdd(
                Vector256.Shuffle(-removedPoint, VectorExtensions.MaskXXYW),
                Vector256.Shuffle(removedPoint, VectorExtensions.MaskYZZW), sumCross);
            maxOutlierCount--;
        }

        plane = null;
        return false;
    }

    public bool TryMerge(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        IPlane other,
        out IPlane? mergedPlane)
    {
        mergedPlane = null;
        if (other is not GeneralPlane otherG)
            return false;

        // Kandidaten = Inlier + Outlier beider Planes; das frische Union-BitSet
        // dient direkt als Arbeitsmenge des Refits
        var candidates = PointIndices.Union(OutlierIndices);
        candidates.UnionWith(otherG.PointIndices);
        candidates.UnionWith(otherG.OutlierIndices);

        if (candidates.Count < 3)
            return false;

        ComputeSums(allPoints, candidates, out var sum, out var sumSq, out var sumCross);

        // Fast-Reject: grober Fit über alle Kandidaten; liegen mehr Punkte als das
        // Outlier-Budget deutlich daneben (4x PlaneThreshold), lohnt kein Refit
        CalculatePlaneInner(candidates.Count, sum, sumSq, sumCross,
            out var mean, out var xx, out var yy, out var zz, out var xy, out var xz, out var yz);
        CalculateNormal(allPoints, candidates, xx, yy, zz, xy, xz, yz, out var normal);

        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(candidates.Count * IPlane.MaxOutliersRatio);
        foreach (int i in candidates)
        {
            if (IPlane.Square(Vector256.Dot(allPoints[i] - mean, normal)) > maxThresholdSq
                && --maxOutlierCount < 0)
                return false;
        }

        if (!TryCreateCore(in precision, allPoints, candidates, sum, sumSq, sumCross, out var merged))
            return false;

        mergedPlane = merged;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeSums(
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet indices,
        out Vector256<double> sum,
        out Vector256<double> sumSq,
        out Vector256<double> sumCross)
    {
        sum = Vector256<double>.Zero;
        sumSq = Vector256<double>.Zero;
        sumCross = Vector256<double>.Zero;
        foreach (int i in indices)
        {
            var p = allPoints[i];
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumCross = Vector256.FusedMultiplyAdd(
                Vector256.Shuffle(p, VectorExtensions.MaskXXYW),
                Vector256.Shuffle(p, VectorExtensions.MaskYZZW), sumCross);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyPoints(
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet indices,
        Span<Vector256<double>> target)
    {
        int write = 0;
        foreach (int i in indices)
            target[write++] = allPoints[i];
    }

    private static void CalculatePlaneFromStats(
        double xx, double yy, double zz, double xy, double xz, double yz,
        out Vector256<double> normal, out Vector256<double> axisX, out Vector256<double> axisY)
    {
        (normal, axisX, _) = SolveJacobi(xx, yy, zz, xy, xz, yz, true);
        if (normal[2] < 0) normal = -normal;
        if (axisX[0] < 0) axisX = -axisX;
        axisY = VectorExtensions.CrossProduct(normal, axisX);
    }

    private static void CalculateNormal(
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet indices,
        double xx, double yy, double zz, double xy, double xz, double yz,
        out Vector256<double> normal)
    {
        if (indices.Count == 3)
        {
            Span<Vector256<double>> pts3 = stackalloc Vector256<double>[3];
            CopyPoints(allPoints, indices, pts3);
            normal = VectorExtensions.CrossProduct(pts3[1] - pts3[0], pts3[2] - pts3[0]);
            double lenZ = Math.Sqrt(Vector256.Sum(normal * normal));
            if (lenZ > 1e-12) normal /= lenZ;
        }
        else
        {
            (normal, _, _) = SolveJacobi(xx, yy, zz, xy, xz, yz, false);
        }
        if (normal[2] < 0) normal = -normal;
    }

    private static int FindOutlier(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet indices,
        Vector256<double> mean,
        Vector256<double> normal)
    {
        double thresholdSq = precision.PlaneThresholdSquared;
        int outlier = -1;
        foreach (int i in indices)
        {
            double current = IPlane.Square(Vector256.Dot(allPoints[i] - mean, normal));
            if (current > thresholdSq)
            {
                thresholdSq = current;
                outlier = i;
            }
        }
        return outlier;
    }

    // --- Mathematische SIMD Kern-Infrastruktur ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CalculatePlaneInner(
        int count, Vector256<double> sum, Vector256<double> sumSq, Vector256<double> sumCross,
        out Vector256<double> mean, out double xx, out double yy, out double zz, out double xy, out double xz, out double yz)
    {
        double invN = 1.0 / count;
        var negMean = sum * (-invN);
        mean = -negMean;

        var variances = Vector256.FusedMultiplyAdd(sum, negMean, sumSq);
        xx = variances[0];
        yy = variances[1];
        zz = variances[2];

        var mean1 = Vector256.Shuffle(sum, VectorExtensions.MaskXXYW);
        var mean2 = Vector256.Shuffle(negMean, VectorExtensions.MaskYZZW);
        var cross = Vector256.FusedMultiplyAdd(mean1, mean2, sumCross);
        xy = cross[0];
        xz = cross[1];
        yz = cross[2];
    }

    private static bool TryCalculatePlane(
        ReadOnlySpan<Vector256<double>> points,
        double xx, double yy, double zz, double xy, double xz, double yz,
        out Vector256<double> normal, out Vector256<double> axisX, out Vector256<double> axisY)
    {
        if (points.Length == 3)
        {
            var v01 = points[1] - points[0];
            var v02 = points[2] - points[0];

            normal = VectorExtensions.CrossProduct(v01, v02);
            double lenZ = Math.Sqrt(Vector256.Sum(normal * normal));
            if (lenZ <= 1e-12)
            {
                // Kollineare oder zusammenfallende Punkte definieren keine Ebene
                axisX = default;
                axisY = default;
                return false;
            }

            normal /= lenZ;
            if (normal[2] < 0)
                normal = -normal;

            axisX = (Vector256.Sum(v01 * v01) >= Vector256.Sum(v02 * v02)) ? v01 : v02;
            axisX /= Math.Sqrt(Vector256.Sum(axisX * axisX));
            if (axisX[0] < 0)
                axisX = -axisX;

            axisY = VectorExtensions.CrossProduct(normal, axisX);
            return true;
        }

        (normal, axisX, _) = SolveJacobi(xx, yy, zz, xy, xz, yz, true);
        if (normal[2] < 0)
            normal = -normal;
        if (axisX[0] < 0)
            axisX = -axisX;
        axisY = VectorExtensions.CrossProduct(normal, axisX);
        return true;
    }

    private static (Vector256<double> EigenVectorMin, Vector256<double> EigenVectorMax, double EigenValueMin) SolveJacobi(
        double d1, double d2, double d3, double off12, double off13, double off23, bool calculateMajorAxis)
    {
        var v1 = Vector256.Create(1.0, 0.0, 0.0, 0.0);
        var v2 = Vector256.Create(0.0, 1.0, 0.0, 0.0);
        var v3 = Vector256.Create(0.0, 0.0, 1.0, 0.0);

        for (int i = 0; i < 8; i++)
        {
            if (Math.Abs(off12) + Math.Abs(off13) + Math.Abs(off23) < 1e-25)
                break;
            Rotate(ref d1, ref d2, ref off12, ref off13, ref off23, ref v1, ref v2);
            Rotate(ref d1, ref d3, ref off13, ref off12, ref off23, ref v1, ref v3);
            Rotate(ref d2, ref d3, ref off23, ref off12, ref off13, ref v2, ref v3);
        }

        Vector256<double> vMin;
        double lambdaMin;

        if (d1 <= d2 && d1 <= d3)
        {
            lambdaMin = d1;
            vMin = v1;
        }
        else if (d2 <= d1 && d2 <= d3)
        {
            lambdaMin = d2;
            vMin = v2;
        }
        else
        {
            lambdaMin = d3;
            vMin = v3;
        }

        if (!calculateMajorAxis)
            return (vMin, Vector256<double>.Zero, lambdaMin);

        Vector256<double> vMax = (vMin == v1) ? ((d2 >= d3) ? v2 : v3)
            : (vMin == v2) ? ((d1 >= d3) ? v1 : v3) : ((d1 >= d2) ? v1 : v2);
        return (vMin, vMax, lambdaMin);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rotate(
        ref double d1,
        ref double d2,
        ref double off,
        ref double a,
        ref double b,
        ref Vector256<double> v1,
        ref Vector256<double> v2)
    {
        if (Math.Abs(off) < 1e-25)
            return;
        double h = d2 - d1;
        double t = (Math.Abs(off) < Math.Abs(h) * 1e-16) ? off / h : (0.5 * h / off < 0 ? -1.0 : 1.0) / (Math.Abs(0.5 * h / off) + double.Hypot(1.0, 0.5 * h / off));
        double c = 1.0 / double.Hypot(1.0, t);
        double s = t * c;
        double tau = s / (1.0 + c);
        d1 = double.FusedMultiplyAdd(-t, off, d1);
        d2 = double.FusedMultiplyAdd(t, off, d2);
        off = 0.0;
        double aOld = a;
        a = double.FusedMultiplyAdd(double.FusedMultiplyAdd(a, tau, b), -s, a);
        b = double.FusedMultiplyAdd(double.FusedMultiplyAdd(-b, tau, aOld), s, b);
        var vc = Vector256.Create(c);
        var vs = Vector256.Create(s);
        var v1Old = v1;
        v1 = Vector256.FusedMultiplyAdd(Vector256.Negate(vs), v2, v1 * vc);
        v2 = Vector256.FusedMultiplyAdd(vs, v1Old, v2 * vc);
    }



    }

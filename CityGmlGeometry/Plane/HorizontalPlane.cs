using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;

public sealed class HorizontalPlane : IPlane
{
    private readonly double _meanX;
    private readonly double _meanY;
    private readonly double _meanZ;
    private readonly double _d;

    private HorizontalPlane(Vector256<double> mean, BitSet pointIndices, BitSet outlierIndices)
    {
        _meanX = mean[0];
        _meanY = mean[1];
        _meanZ = mean[2];
        _d = -_meanZ;
        PointIndices = pointIndices;
        OutlierIndices = outlierIndices;
    }

    public Vector256<double> Normal => VectorExtensions.NegUnitZ;
    public double D => _d;

    public BitSet PointIndices { get; }
    public BitSet OutlierIndices { get; }


    public double DistanceToPoint(in Vector256<double> point)
    {
        return -point[2] - _d;
    }


    public IPlane Flipped() => this;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToPlane(in Vector256<double> point, out double differenceSquared)
    {
        double difference = point[2] - _meanZ;
        differenceSquared = difference * difference;
        return point.WithElement(2, _meanZ);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> ProjectToLocal(in Vector256<double> point3d)
        => Vector128.Create(point3d[0] - _meanX, _meanY - point3d[1]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToGlobal(in Vector128<double> point2d)
        => Vector256.Create(point2d[0] + _meanX, _meanY - point2d[1], _meanZ, 0.0);

    // --- BitSet-basierter TryCreate/TryMerge ---

    public static bool TryCreate(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out HorizontalPlane? plane)
    {
        if (candidateIndices.Count < 3)
        {
            plane = null;
            return false;
        }

        var sum = Vector256<double>.Zero;
        foreach (int i in candidateIndices)
            sum += allPoints[i];

        return TryCreateCore(in precision, allPoints, candidateIndices.Clone(), sum, out plane);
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
        out HorizontalPlane? plane)
    {
        int maxOutlierCount = (int)(inliers.Count * IPlane.MaxOutliersRatio);
        var outliers = new BitSet();

        while (inliers.Count >= 3 && maxOutlierCount >= 0)
        {
            double meanZ = sum[2] / inliers.Count;
            int outlier = FindOutlier(in precision, allPoints, inliers, meanZ);
            if (outlier < 0)
            {
                var mean = sum * (1.0 / inliers.Count);
                plane = new HorizontalPlane(mean, inliers, outliers);
                return true;
            }

            inliers.Remove(outlier);
            outliers.Set(outlier);
            sum -= allPoints[outlier];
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
        if (other is not HorizontalPlane otherH)
            return false;

        // Kandidaten = Inlier + Outlier beider Planes; das frische Union-BitSet
        // dient direkt als Arbeitsmenge des Refits
        var candidates = PointIndices.Union(OutlierIndices);
        candidates.UnionWith(otherH.PointIndices);
        candidates.UnionWith(otherH.OutlierIndices);

        if (candidates.Count < 3)
            return false;

        var sum = Vector256<double>.Zero;
        foreach (int i in candidates)
            sum += allPoints[i];

        // Fast-Reject: liegen mehr Punkte als das Outlier-Budget deutlich
        // daneben (4x PlaneThreshold), lohnt kein Refit
        double meanZ = sum[2] / candidates.Count;
        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(candidates.Count * IPlane.MaxOutliersRatio);
        foreach (int i in candidates)
        {
            double dist = allPoints[i][2] - meanZ;
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
                return false;
        }

        if (!TryCreateCore(in precision, allPoints, candidates, sum, out var merged))
            return false;

        mergedPlane = merged;
        return true;
    }

    private static int FindOutlier(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet indices,
        double meanZ)
    {
        double thresholdSq = precision.PlaneThresholdSquared;
        int outlier = -1;
        foreach (int i in indices)
        {
            double dist = allPoints[i][2] - meanZ;
            double current = IPlane.Square(dist);
            if (current > thresholdSq)
            {
                thresholdSq = current;
                outlier = i;
            }
        }
        return outlier;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DiHedralAngleCosTo(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => 1.0,
            VerticalPlane => 0.0,
            GeneralPlane g => Math.Abs(g.Normal[2]),
            _ => double.NaN,
        };
    }

    public double NormalDot(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => 1.0,
            VerticalPlane => 0.0,
            GeneralPlane g => -g.Normal[2],
            _ => double.NaN,
        };
    }



    }

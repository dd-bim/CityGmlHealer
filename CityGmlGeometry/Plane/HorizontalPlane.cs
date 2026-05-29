using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;

public sealed class HorizontalPlane : IPlane
{
    private readonly double _meanX;
    private readonly double _meanY;
    private readonly double _meanZ;
    private readonly double _d;
    private readonly Vector256<double> _sum;

    private HorizontalPlane(
        Vector256<double> mean,
        double weight,
        Vector256<double> sum,
        ReadOnlySpan<Vector256<double>> inputPoints3d)
    {
        _meanX = mean[0];
        _meanY = mean[1];
        _meanZ = mean[2];
        _d = -_meanZ;
        Weight = weight;
        _sum = sum;
        InputPoints3d = inputPoints3d.ToArray();
    }

    public Vector256<double> Normal => VectorExtensions.NegUnitZ;
    public double Weight { get; }
    public double D => _d;
    public int Count => InputPoints3d.Length;

    public Vector256<double>[] InputPoints3d { get; }


    public double DistanceToPoint(in Vector256<double> point)
    {
        return -point[2] - _d;
    }


    public static bool TryCreate(
        in Precision precision,
        Span<Vector256<double>> points,
        out HorizontalPlane? plane)
    {
        if (points.Length < 3)
        {
            plane = null;
            return false;
        }

        var sum = Vector256<double>.Zero;
        var sumSq = Vector256<double>.Zero;
        foreach (var p in points)
        {
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
        }

        int maxOutlierCount = (int)(points.Length * IPlane.MaxOutliersRatio);

        while (points.Length >= 3 && maxOutlierCount >= 0)
        {
            var mean = sum * (1.0 / points.Length);
            int outlier = FindOutlier(in precision, points, mean[2]);
            if (outlier < 0)
            {
                double weight = ComputeWeight(points.Length, sum, sumSq);
                plane = new HorizontalPlane(mean, weight, sum, points);
                return true;
            }

            RemovePoint(outlier, ref points, ref sum, ref sumSq);
            maxOutlierCount--;
        }

        plane = null;
        return false;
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

    public bool TryMerge(in Precision precision, IPlane other, out IPlane? mergedPlane)
    {
        mergedPlane = null;
        if (other is not HorizontalPlane otherHorizontal)
        {
            return false;
        }

        int count = Count + otherHorizontal.Count;
        double meanZ = (_sum[2] + otherHorizontal._sum[2]) / count;

        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(Count * IPlane.MaxOutliersRatio);
        foreach (var p in InputPoints3d)
        {
            double dist = p[2] - meanZ;
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }

        maxOutlierCount = (int)(otherHorizontal.Count * IPlane.MaxOutliersRatio);
        foreach (var p in otherHorizontal.InputPoints3d)
        {
            double dist = p[2] - meanZ;
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }

        var points = new Vector256<double>[InputPoints3d.Length + otherHorizontal.InputPoints3d.Length];
        InputPoints3d.CopyTo(points, 0);
        otherHorizontal.InputPoints3d.CopyTo(points, InputPoints3d.Length);
        points = VectorExtensions.DeduplicatePoints(points, precision, out _);

        if (!TryCreate(in precision, points, out var mergedHorizontal))
        {
            return false;
        }

        mergedPlane = mergedHorizontal;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DiHedralAngleCosTo(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => 1.0,
            VerticalPlane => 0.0,
            GeneralPlane g => g.Normal[2],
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

    private static int FindOutlier(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        double meanZ)
    {
        double thresholdSq = precision.PlaneThresholdSquared;
        int outlier = -1;
        for (int i = 0; i < points.Length; i++)
        {
            double dist = points[i][2] - meanZ;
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
    private static void RemovePoint(int outlier, ref Span<Vector256<double>> points, ref Vector256<double> sum, ref Vector256<double> sumSq)
    {
        var point = points[outlier];
        points[outlier] = points[^1];
        points = points[..^1];
        sum -= point;
        sumSq = Vector256.FusedMultiplyAdd(-point, point, sumSq);
    }

    private static double ComputeWeight(int count, Vector256<double> sum, Vector256<double> sumSq)
    {
        double invN = 1.0 / count;
        var negMean = sum * (-invN);
        var ss = Vector256.FusedMultiplyAdd(sum, negMean, sumSq);
        double areaWeight = Vector128.Sum(ss.GetLower());
        double ssZ = Math.Max(0.0, ss[2]);
        double varMeanZ = ssZ / ((double)count * (count - 1));
        return Math.Sqrt(areaWeight / Math.Max(varMeanZ, 1e-18));
    }
}

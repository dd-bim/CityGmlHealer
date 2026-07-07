using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;

public sealed class HorizontalPlane : IPlane
{
    private readonly double _meanX;
    private readonly double _meanY;
    private readonly double _meanZ;
    private readonly double _d;

    private HorizontalPlane(Vector256<double> mean)
    {
        _meanX = mean[0];
        _meanY = mean[1];
        _meanZ = mean[2];
        _d = -_meanZ;
    }

    public Vector256<double> Normal => VectorExtensions.NegUnitZ;
    public double D => _d;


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
        foreach (var p in points)
        {
            sum += p;
        }

        return TryCreate(in precision, points, sum, out plane);
    }

    private static bool TryCreate(
        in Precision precision,
        Span<Vector256<double>> points,
        Vector256<double> sum,
        out HorizontalPlane? plane)
    {
        int maxOutlierCount = (int)(points.Length * IPlane.MaxOutliersRatio);

        while (points.Length >= 3 && maxOutlierCount >= 0)
        {
            var mean = sum * (1.0 / points.Length);
            int outlier = FindOutlier(in precision, points, mean[2]);
            if (outlier < 0)
            {
                plane = new HorizontalPlane(mean);
                return true;
            }

            RemovePoint(outlier, ref points, ref sum);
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

    public bool TryMerge(in Precision precision, IPlane other, Span<Vector256<double>> unionPoints, out IPlane? mergedPlane)
    {
        mergedPlane = null;
        if (other is not HorizontalPlane || unionPoints.Length < 3)
        {
            return false;
        }

        var sum = Vector256<double>.Zero;
        foreach (var p in unionPoints)
        {
            sum += p;
        }

        // Fast-Reject: liegen mehr Punkte als das Outlier-Budget deutlich
        // daneben (4x PlaneThreshold), lohnt kein Refit
        double meanZ = sum[2] / unionPoints.Length;
        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(unionPoints.Length * IPlane.MaxOutliersRatio);
        foreach (var p in unionPoints)
        {
            double dist = p[2] - meanZ;
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }

        if (!TryCreate(in precision, unionPoints, sum, out var mergedHorizontal))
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
    private static void RemovePoint(int outlier, ref Span<Vector256<double>> points, ref Vector256<double> sum)
    {
        var point = points[outlier];
        points[outlier] = points[^1];
        points = points[..^1];
        sum -= point;
    }

}

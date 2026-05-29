using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;


public sealed class GeneralPlane : IPlane
{
    private readonly double _d;
    private readonly Vector256<double> _sum;
    private readonly Vector256<double> _sumSq;
    private readonly Vector256<double> _sumCross;
    private readonly Vector256<double> _mean;
    private readonly Vector256<double> _axisX;
    private readonly Vector256<double> _axisY;

    private GeneralPlane(
        Vector256<double> mean,
        Vector256<double> normal,
        Vector256<double> axisX,
        Vector256<double> axisY,
        double weight,
        Vector256<double> sum,
        Vector256<double> sumSq,
        Vector256<double> sumCross,
        ReadOnlySpan<Vector256<double>> inputPoints3d)
    {
        _mean = mean;
        Normal = normal;
        _axisX = axisX;
        _axisY = axisY;
        _d = Vector256.Dot(normal, mean);
        Weight = weight;
        _sum = sum;
        _sumSq = sumSq;
        _sumCross = sumCross;
        InputPoints3d = inputPoints3d.ToArray();
    }

    public PlaneKind Kind => PlaneKind.General;
    public Vector256<double> Normal { get; }
    public double Weight { get; }
    public double D => _d;
    public int Count => InputPoints3d.Length;
    public Vector256<double>[] InputPoints3d { get; }
   
    public double DistanceToPoint(in Vector256<double> point)
    {
        return Vector256.Dot(Normal, point) - _d;
    }

    public static bool TryCreate(
        in Precision precision,
        Span<Vector256<double>> points,
        out GeneralPlane? plane)
    {
        if (points.Length < 3)
        {
            plane = null;
            return false;
        }

        var sum = Vector256<double>.Zero;
        var sumSq = Vector256<double>.Zero;
        var sumCross = Vector256<double>.Zero;
        foreach (var p in points)
        {
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumCross = Vector256.FusedMultiplyAdd(Vector256.Shuffle(p, VectorExtensions.MaskXXYW), Vector256.Shuffle(p, VectorExtensions.MaskYZZW), sumCross);
        }

        int maxOutlierCount = (int)(points.Length * IPlane.MaxOutliersRatio);

        while (points.Length >= 3 && maxOutlierCount >= 0)
        {
            CalculatePlane(points.Length, sum, sumSq, sumCross, out var mean, out var normal, out double weight);
            int outlier = FindOutlier(in precision, points, mean, normal);
            if (outlier < 0)
            {
                normal.CreateOrthonormalBasis(out var axisX, out var axisY);
                plane = new GeneralPlane(mean, normal, axisX, axisY, weight, sum, sumSq, sumCross, points);
                return true;
            }

            RemovePoint(outlier, ref points, ref sum, ref sumSq, ref sumCross);
            maxOutlierCount--;
        }

        plane = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DiHedralAngleCosTo(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => Normal[2],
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
        => new GeneralPlane(_mean, -Normal, _axisX, -_axisY, Weight, _sum, _sumSq, _sumCross, InputPoints3d);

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

    public bool TryMerge(in Precision precision, IPlane other, out IPlane? mergedPlane)
    {
        mergedPlane = null;
        if (other is not GeneralPlane otherGeneral)
        {
            return false;
        }

        int count = Count + otherGeneral.Count;
        var sum = _sum + otherGeneral._sum;
        var sumSq = _sumSq + otherGeneral._sumSq;
        var sumCross = _sumCross + otherGeneral._sumCross;

        CalculatePlane(count, sum, sumSq, sumCross, out var mean, out var normal, out _);

        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(Count * IPlane.MaxOutliersRatio);
        foreach (var p in InputPoints3d)
        {
            double dist = Vector256.Dot(p - mean, normal);
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }

        maxOutlierCount = (int)(otherGeneral.Count * IPlane.MaxOutliersRatio);
        foreach (var p in otherGeneral.InputPoints3d)
        {
            double dist = Vector256.Dot(p - mean, normal);
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }


        var points = new Vector256<double>[InputPoints3d.Length + otherGeneral.InputPoints3d.Length];
        InputPoints3d.CopyTo(points, 0);
        otherGeneral.InputPoints3d.CopyTo(points, InputPoints3d.Length);
        points = VectorExtensions.DeduplicatePoints(points, precision, out _);


        if (!TryCreate(in precision, points, out var mergedGeneral))
        {
            return false;
        }

        mergedPlane = mergedGeneral;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RemovePoint(int outlier, ref Span<Vector256<double>> points, ref Vector256<double> sum, ref Vector256<double> sumSq, ref Vector256<double> sumCross)
    {
        var point = points[outlier];
        points[outlier] = points[^1];
        points = points[..^1];
        sum -= point;
        sumSq = Vector256.FusedMultiplyAdd(-point, point, sumSq);
        sumCross = Vector256.FusedMultiplyAdd(Vector256.Shuffle(-point, VectorExtensions.MaskXXYW), Vector256.Shuffle(point, VectorExtensions.MaskYZZW), sumCross);
    }

    private static int FindOutlier(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        Vector256<double> mean,
        Vector256<double> normal)
    {
        double thresholdSq = precision.PlaneThresholdSquared;
        int outlier = -1;
        for (int i = 0; i < points.Length; i++)
        {
            double current = IPlane.Square(Vector256.Dot(points[i] - mean, normal));
            if (current > thresholdSq)
            {
                thresholdSq = current;
                outlier = i;
            }
        }

        return outlier;
    }

    private static void CalculatePlane(
        int count,
        Vector256<double> sum,
        Vector256<double> sumSq,
        Vector256<double> sumCross,
        out Vector256<double> mean,
        out Vector256<double> normal,
        out double weight)
    {
        double invN = 1.0 / count;
        var negMean = sum * (-invN);
        mean = -negMean;

        var variances = Vector256.FusedMultiplyAdd(sum, negMean, sumSq);
        double xx = variances[0];
        double yy = variances[1];
        double zz = variances[2];
        double trace = Vector256.Sum(variances);

        var mean1 = Vector256.Shuffle(sum, VectorExtensions.MaskXXYW);
        var mean2 = Vector256.Shuffle(negMean, VectorExtensions.MaskYZZW);
        var cross = Vector256.FusedMultiplyAdd(mean1, mean2, sumCross);
        double xy = cross[0];
        double xz = cross[1];
        double yz = cross[2];

        (normal, double lambdaMin) = SolveJacobi(xx, yy, zz, xy, xz, yz);
        if (normal[2] < 0)
        {  // Ensure the normal points upwards.
            normal = -normal;
        }

        double areaWeight = Math.Max(0.0, trace - lambdaMin);
        double varNormal = lambdaMin / ((double)count * (count - 1));
        weight = Math.Sqrt(areaWeight / Math.Max(varNormal, 1e-18));
    }

    private static (Vector256<double> EigenVector, double EigenValue) SolveJacobi(
        double d1,
        double d2,
        double d3,
        double off12,
        double off13,
        double off23)
    {
        var v1 = Vector256.Create(1.0, 0.0, 0.0, 0.0);
        var v2 = Vector256.Create(0.0, 1.0, 0.0, 0.0);
        var v3 = Vector256.Create(0.0, 0.0, 1.0, 0.0);

        for (int i = 0; i < 8; i++)
        {
            if (Math.Abs(off12) + Math.Abs(off13) + Math.Abs(off23) < 1e-25)
            {
                break;
            }

            Rotate(ref d1, ref d2, ref off12, ref off13, ref off23, ref v1, ref v2);
            Rotate(ref d1, ref d3, ref off13, ref off12, ref off23, ref v1, ref v3);
            Rotate(ref d2, ref d3, ref off23, ref off12, ref off13, ref v2, ref v3);
        }

        if (d1 <= d2 && d1 <= d3) return (v1, d1);
        if (d2 <= d3) return (v2, d2);
        return (v3, d3);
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
        {
            return;
        }

        double h = d2 - d1;
        double t;
        if (Math.Abs(off) < Math.Abs(h) * 1e-16)
        {
            t = off / h;
        }
        else
        {
            double theta = 0.5 * h / off;
            t = 1.0 / (Math.Abs(theta) + double.Hypot(1.0, theta));
            if (theta < 0)
            {
                t = -t;
            }
        }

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
        Vector256<double> v1Old = v1;
        v1 = Vector256.FusedMultiplyAdd(Vector256.Negate(vs), v2, v1 * vc);
        v2 = Vector256.FusedMultiplyAdd(vs, v1Old, v2 * vc);
    }
}

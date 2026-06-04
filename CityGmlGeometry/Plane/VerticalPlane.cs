

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;

public sealed class VerticalPlane : IPlane
{
    private readonly Vector128<double> _meanXY;
    internal readonly Vector128<double> _normalXY;
    private readonly Vector128<double> _axisXy;
    private readonly double _meanZ;
    private readonly double _d;
    private readonly Vector256<double> _sum;
    private readonly Vector256<double> _sumSq;
    private readonly double _sumXY;

    private VerticalPlane(
        Vector256<double> mean,
        Vector256<double> normal,
        Vector256<double> axisX,
        Vector256<double> sum,
        Vector256<double> sumSq,
        double sumXY,
        ReadOnlySpan<Vector256<double>> inputPoints3d)
    {
        Mean = mean;
        Normal = normal;
        AxisX = axisX;
        _meanXY = mean.GetLower();
        _normalXY = normal.GetLower();
        _axisXy = axisX.GetLower();
        _meanZ = mean[2];
        _d = Vector128.Dot(_normalXY, _meanXY);
        _sum = sum;
        _sumSq = sumSq;
        _sumXY = sumXY;
        InputPoints3d = inputPoints3d.ToArray();
    }

    public PlaneKind Kind => PlaneKind.Vertical;
    public Vector256<double> Mean { get; }
    public Vector256<double> Normal { get; }
    public double D => _d;
    public int Count => InputPoints3d.Length;

    public Vector256<double>[] InputPoints3d { get; }

    private Vector256<double> AxisX { get; }

    public static bool TryCreate(
        in Precision precision,
        Span<Vector256<double>> points,
        out VerticalPlane? plane)
    {
        if (points.Length < 3)
        {
            plane = null;
            return false;
        }

        if (points.Length == 3)
        {
            return From3Points(precision, points, out plane);
        }

        var sum = Vector256<double>.Zero;
        var sumSq = Vector256<double>.Zero;
        double sumXY = 0;
        foreach (var p in points)
        {
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumXY = double.FusedMultiplyAdd(p[0], p[1], sumXY);
        }

        int maxOutlierCount = (int)(points.Length * IPlane.MaxOutliersRatio);

        while (points.Length >= 3 && maxOutlierCount >= 0)
        {
            CalculatePlane(points.Length, sum, sumSq, sumXY, out var mean, out var normal2);
            int outlier = FindOutlier(in precision, points, mean.GetLower(), normal2);
            if (outlier < 0)
            {
                var normal = Vector256.Create(normal2, Vector128<double>.Zero);
                double nx = normal2[0];
                double ny = normal2[1];
                var axisX = Vector256.Create(Vector128.Create(-ny, nx), Vector128<double>.Zero);
                plane = new VerticalPlane(mean, normal, axisX, sum, sumSq, sumXY, points);
                return true;
            }

            RemovePoint(outlier, ref points, ref sum, ref sumSq, ref sumXY);
            maxOutlierCount--;
        }

        plane = null;
        return false;
    }

    private static bool From3Points(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        out VerticalPlane? plane)
    {
        var p0 = points[0];
        var p1 = points[1];
        var p2 = points[2];
        var p0l = p0.GetLower();
        var p1l = p1.GetLower();
        var p2l = p2.GetLower();

        // 1. Berechne die quadrierten 2D-Distanzen zwischen den Punkten in der X-Y-Ebene
        var diff01 = p1l - p0l;
        var diff02 = p2l - p0l;
        var diff12 = p2l - p1l;

        double d01Sq = Vector128.Dot(diff01, diff01);
        double d02Sq = Vector128.Dot(diff02, diff02);
        double d12Sq = Vector128.Dot(diff12, diff12);

        // 2. Finde die zwei am weitesten entfernten Punkte. 
        // Deren Differenzvektor ist die stabilste Wandrichtung (X-Achse).
        Vector128<double> edgeX = 
              d01Sq >= d02Sq && d01Sq >= d12Sq ? diff01 
            : d02Sq >= d12Sq                   ? diff02 
                                               : diff12;
        
        double lenX = Math.Sqrt(Vector128.Dot(edgeX, edgeX));

        // Falls alle 3 Punkte in X-Y exakt übereinanderliegen (degeneriertes Polygon)
        if (lenX < precision.PlaneThreshold)
        {
            plane = null;
            return false;
        }

        edgeX /= lenX; // Normalisieren der lokalen X-Achse

        // 3. Die Normale steht senkrecht auf der Wandrichtung: (-y, x)
        var normal = Vector256.Create(-edgeX[1], edgeX[0], 0, 0);

        // 4. Schwerpunkt (Mean) berechnen (3D)
        double inv3 = 1.0 / 3.0;
        var sum = p0 + p1 + p2;
        var mean = sum * inv3;

        // 5. Vollständige 3D-Vektoren für das lokale System zusammenbauen
        var axisX = Vector256.Create(edgeX, Vector128<double>.Zero);

        // 6. Die für die Klasse benötigten Summen-Akkumulatoren einmalig berechnen
        var sumSq = Vector256.FusedMultiplyAdd(p0, p0, 
            Vector256.FusedMultiplyAdd(p1, p1, p2 * p2));
        double sumXY = double.FusedMultiplyAdd(p0[0], p0[1], 
            double.FusedMultiplyAdd(p1[0], p1[1], p2[0] * p2[1]));

        plane = new VerticalPlane(mean, normal, axisX, sum, sumSq, sumXY, points);
        return true;
    }

    public bool TryMerge(in Precision precision, IPlane other, out IPlane? mergedPlane)
    {
        mergedPlane = null;
        if (other is not VerticalPlane otherVertical)
        {
            return false;
        }

        //double distTol = 8.0 * precision.PlaneThreshold;
        //double dDelta = Math.Min(Math.Abs(_d - otherVertical._d), Math.Abs(_d + otherVertical._d));
        //if (dDelta > distTol || Math.Abs(Vector256.Dot(Normal, otherVertical.Normal)) < 0.5)
        //{
        //    return false;
        //}

        int count = Count + otherVertical.Count;
        var sum = _sum + otherVertical._sum;
        var sumSq = _sumSq + otherVertical._sumSq;
        var sumXY = _sumXY + otherVertical._sumXY;

        CalculatePlane(count, sum, sumSq, sumXY, out var mean3D, out var normal);
        var mean = mean3D.GetLower();

        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(Count * IPlane.MaxOutliersRatio);
        foreach (var p in InputPoints3d)
        {
            double dist = Vector128.Dot(p.GetLower() - mean, normal);
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }

        maxOutlierCount = (int)(otherVertical.Count * IPlane.MaxOutliersRatio);
        foreach (var p in otherVertical.InputPoints3d)
        {
            double dist = Vector128.Dot(p.GetLower() - mean, normal);
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }


        var points = new Vector256<double>[InputPoints3d.Length + otherVertical.InputPoints3d.Length];
        InputPoints3d.CopyTo(points, 0);
        otherVertical.InputPoints3d.CopyTo(points, InputPoints3d.Length);
        points = VectorExtensions.DeduplicatePoints(points, precision, out _);

        if (!TryCreate(in precision, points, out var mergedVertical))
        {
            return false;
        }

        mergedPlane = mergedVertical;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RemovePoint(int outlier, ref Span<Vector256<double>> points,
        ref Vector256<double> sum,
        ref Vector256<double> sumSq,
        ref double sumXY)
    {
        var point = points[outlier];
        points[outlier] = points[^1];
        points = points[..^1];
        sum -= point;
        sumSq = Vector256.FusedMultiplyAdd(-point, point, sumSq);
        sumXY = double.FusedMultiplyAdd(-point[0], point[1], sumXY);
    }

    private static int FindOutlier(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        Vector128<double> mean,
        Vector128<double> normal)
    {
        double thresholdSq = precision.PlaneThresholdSquared;
        int outlier = -1;
        for (int i = 0; i < points.Length; i++)
        {
            double current = IPlane.Square(Vector128.Dot(points[i].GetLower() - mean, normal));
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
        double sumXY,
        out Vector256<double> mean,
        out Vector128<double> normal)
    {
        double invN = 1.0 / count;
        var negMean = sum * (-invN);
        mean = -negMean;

        var ss = Vector256.FusedMultiplyAdd(sum, negMean, sumSq);
        double xy2 = Math.ScaleB(double.FusedMultiplyAdd(sum[0], negMean[1], sumXY), 1);
        double gap = ss[0] - ss[1];
        double disc = double.Hypot(gap, xy2);
        double nx;
        double ny;
        if (gap > 0)
        {
            nx = disc - gap;
            ny = -xy2;
        }
        else
        {
            nx = xy2;
            ny = -(disc + gap);
        }

        double length = double.Hypot(nx, ny);
        normal = length < 1e-25 ? Vector128.Create(0.0, 1.0) : Vector128.Create(nx / length, ny / length);
    }


    public double DistanceToPoint(in Vector256<double> point)
    {
        return Vector128.Dot(Normal.GetLower(), point.GetLower()) - _d;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DiHedralAngleCosTo(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => 0.0,
            VerticalPlane v => Math.Abs(Vector128.Dot(_normalXY, v._normalXY)),
            GeneralPlane g => Math.Abs(Vector128.Dot(_normalXY, g.Normal.GetLower())),
            _ => double.NaN,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double NormalDot(IPlane? other)
    {
        return other switch
        {
            HorizontalPlane => 0.0,
            VerticalPlane v => Vector128.Dot(_normalXY, v._normalXY),
            GeneralPlane g => Vector128.Dot(_normalXY, g.Normal.GetLower()),
            _ => double.NaN,
        };
    }


    public IPlane Flipped()
        => new VerticalPlane(Mean, -Normal, -AxisX, _sum, _sumSq, _sumXY, InputPoints3d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToPlane(in Vector256<double> point, out double differenceSquared)
    {
        var pxy = point.GetLower();
        var d = pxy - _meanXY;
        double dist = Vector128.Dot(d, _normalXY);
        differenceSquared = dist * dist;
        return Vector256.Create(Vector128.FusedMultiplyAdd(_normalXY, Vector128.Create(-dist), pxy), point.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> ProjectToLocal(in Vector256<double> point3d)
    {
        double px = Vector128.Dot(point3d.GetLower() - _meanXY, _axisXy);
        double py = point3d[2] - _meanZ;
        return Vector128.Create(px, py);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToGlobal(in Vector128<double> point2d)
    {
        var px = Vector128.Create(point2d[0]);
        var pxy = Vector128.FusedMultiplyAdd(_axisXy, px, _meanXY);
        double z = _meanZ + point2d[1];
        return Vector256.Create(pxy, Vector128.Create(z, 0.0));
    }


}

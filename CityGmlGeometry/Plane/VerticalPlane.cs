

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;

public sealed class VerticalPlane : IPlane
{
    private readonly Vector256<double> _mean;
    private readonly Vector256<double> _axisX;
    private readonly Vector128<double> _meanXY;
    internal readonly Vector128<double> _normalXY;
    private readonly Vector128<double> _axisXy;
    private readonly double _meanZ;
    private readonly double _d;

    private VerticalPlane(
        Vector256<double> mean,
        Vector256<double> normal,
        Vector256<double> axisX)
    {
        _mean = mean;
        Normal = normal;
        _axisX = axisX;
        _meanXY = mean.GetLower();
        _normalXY = normal.GetLower();
        _axisXy = axisX.GetLower();
        _meanZ = mean[2];
        _d = Vector128.Dot(_normalXY, _meanXY);
    }

    public Vector256<double> Normal { get; }
    public double D => _d;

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

        ComputeSums(points, out var sum, out var sumSq, out var sumXY);
        return TryCreate(in precision, points, sum, sumSq, sumXY, out plane);
    }

    private static bool TryCreate(
        in Precision precision,
        Span<Vector256<double>> points,
        Vector256<double> sum,
        Vector256<double> sumSq,
        double sumXY,
        out VerticalPlane? plane)
    {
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
                plane = new VerticalPlane(mean, normal, axisX);
                return true;
            }

            RemovePoint(outlier, ref points, ref sum, ref sumSq, ref sumXY);
            maxOutlierCount--;
        }

        plane = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeSums(
        ReadOnlySpan<Vector256<double>> points,
        out Vector256<double> sum,
        out Vector256<double> sumSq,
        out double sumXY)
    {
        sum = Vector256<double>.Zero;
        sumSq = Vector256<double>.Zero;
        sumXY = 0;
        foreach (var p in points)
        {
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumXY = double.FusedMultiplyAdd(p[0], p[1], sumXY);
        }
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
        var normalXY = Vector128.Create(-edgeX[1], edgeX[0]);
        var normal = Vector256.Create(normalXY, Vector128<double>.Zero);

        // 4. Schwerpunkt (Mean) berechnen (3D)
        double inv3 = 1.0 / 3.0;
        var sum = p0 + p1 + p2;
        var mean = sum * inv3;

        // Alle drei Punkte müssen innerhalb der Toleranz zur vertikalen Ebene liegen
        // (bei >3 Punkten übernimmt das FindOutlier — hier explizit prüfen)
        var meanXY = mean.GetLower();
        double thresholdSq = precision.PlaneThresholdSquared;
        if (IPlane.Square(Vector128.Dot(p0l - meanXY, normalXY)) > thresholdSq
            || IPlane.Square(Vector128.Dot(p1l - meanXY, normalXY)) > thresholdSq
            || IPlane.Square(Vector128.Dot(p2l - meanXY, normalXY)) > thresholdSq)
        {
            plane = null;
            return false;
        }

        // 5. Vollständige 3D-Vektoren für das lokale System zusammenbauen
        var axisX = Vector256.Create(edgeX, Vector128<double>.Zero);

        plane = new VerticalPlane(mean, normal, axisX);
        return true;
    }

    public bool TryMerge(in Precision precision, IPlane other, Span<Vector256<double>> unionPoints, out IPlane? mergedPlane)
    {
        mergedPlane = null;
        if (other is not VerticalPlane || unionPoints.Length < 3)
        {
            return false;
        }

        ComputeSums(unionPoints, out var sum, out var sumSq, out var sumXY);

        // Fast-Reject: grober Fit über alle Punkte; liegen mehr Punkte als das
        // Outlier-Budget deutlich daneben (4x PlaneThreshold), lohnt kein Refit
        CalculatePlane(unionPoints.Length, sum, sumSq, sumXY, out var mean3D, out var normal);
        var mean = mean3D.GetLower();

        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(unionPoints.Length * IPlane.MaxOutliersRatio);
        foreach (var p in unionPoints)
        {
            double dist = Vector128.Dot(p.GetLower() - mean, normal);
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
            {
                return false;
            }
        }

        if (!TryCreate(in precision, unionPoints, sum, sumSq, sumXY, out var mergedVertical))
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

        // Eigenvektor zum kleinsten Eigenwert der 2x2-Kovarianz; pro Vorzeichen von gap
        // die auslöschungsfreie Formel wählen, damit auch achsparallele Wände (xy2 == 0)
        // die korrekte Normale liefern.
        double nx;
        double ny;
        if (gap > 0)
        {
            nx = -xy2;
            ny = gap + disc;
        }
        else
        {
            nx = disc - gap;
            ny = -xy2;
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
        => new VerticalPlane(_mean, -Normal, -_axisX);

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

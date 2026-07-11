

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
        Vector256<double> axisX,
        BitSet pointIndices,
        BitSet outlierIndices)
    {
        _mean = mean;
        Normal = normal;
        _axisX = axisX;
        _meanXY = mean.GetLower();
        _normalXY = normal.GetLower();
        _axisXy = axisX.GetLower();
        _meanZ = mean[2];
        _d = Vector128.Dot(_normalXY, _meanXY);
        PointIndices = pointIndices;
        OutlierIndices = outlierIndices;
    }

    public Vector256<double> Normal { get; }
    public double D => _d;

    public BitSet PointIndices { get; }
    public BitSet OutlierIndices { get; }

    private static bool From3Points(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> points,
        BitSet inliers,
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

        // 3. Die Normale steht senkrecht auf der Wandrichtung: (y, -x) -- Konvention muss mit
        // CalculatePlane (>=4 Punkte, axisX = (-ny, nx), also normal = -R90(axisX)) uebereinstimmen;
        // vorher wurde hier +R90(axisX) verwendet, ein tatsaechlich entgegengesetztes Vorzeichen
        // (Root-Cause der seit Stufe-1b unerklaerten Haendigkeits-Restinkonsistenz bei Waenden,
        // die aus genau 3 Punkten gefittet werden).
        var normalXY = Vector128.Create(edgeX[1], -edgeX[0]);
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

        plane = new VerticalPlane(mean, normal, axisX, inliers, new BitSet());
        return true;
    }

    // --- BitSet-basierter TryCreate/TryMerge ---

    public static bool TryCreate(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out VerticalPlane? plane)
    {
        if (candidateIndices.Count < 3)
        {
            plane = null;
            return false;
        }

        if (candidateIndices.Count == 3)
        {
            Span<Vector256<double>> pts3 = stackalloc Vector256<double>[3];
            CopyPoints(allPoints, candidateIndices, pts3);
            return From3Points(in precision, pts3, candidateIndices.Clone(), out plane);
        }

        ComputeSums(allPoints, candidateIndices, out var sum, out var sumSq, out var sumXY);
        return TryCreateCore(in precision, allPoints, candidateIndices.Clone(), sum, sumSq, sumXY, out plane);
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
        double sumXY,
        out VerticalPlane? plane)
    {
        int maxOutlierCount = (int)(inliers.Count * IPlane.MaxOutliersRatio);
        var outliers = new BitSet();

        while (inliers.Count >= 3 && maxOutlierCount >= 0)
        {
            CalculatePlane(inliers.Count, sum, sumSq, sumXY, out var mean, out var normal2);
            int outlier = FindOutlier(in precision, allPoints, inliers, mean.GetLower(), normal2);
            if (outlier < 0)
            {
                var normal = Vector256.Create(normal2, Vector128<double>.Zero);
                double nx = normal2[0], ny = normal2[1];
                var axisX = Vector256.Create(Vector128.Create(-ny, nx), Vector128<double>.Zero);

                plane = new VerticalPlane(mean, normal, axisX, inliers, outliers);
                return true;
            }

            inliers.Remove(outlier);
            outliers.Set(outlier);
            var removedPoint = allPoints[outlier];
            sum -= removedPoint;
            sumSq = Vector256.FusedMultiplyAdd(-removedPoint, removedPoint, sumSq);
            sumXY = double.FusedMultiplyAdd(-removedPoint[0], removedPoint[1], sumXY);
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
        if (other is not VerticalPlane otherV)
            return false;

        // Kandidaten = Inlier + Outlier beider Planes; das frische Union-BitSet
        // dient direkt als Arbeitsmenge des Refits
        var candidates = PointIndices.Union(OutlierIndices);
        candidates.UnionWith(otherV.PointIndices);
        candidates.UnionWith(otherV.OutlierIndices);

        if (candidates.Count < 3)
            return false;

        ComputeSums(allPoints, candidates, out var sum, out var sumSq, out var sumXY);

        // Fast-Reject: grober Fit über alle Kandidaten; liegen mehr Punkte als das
        // Outlier-Budget deutlich daneben (4x PlaneThreshold), lohnt kein Refit
        CalculatePlane(candidates.Count, sum, sumSq, sumXY, out var mean3D, out var normal);
        var mean = mean3D.GetLower();
        double maxThresholdSq = 16 * precision.PlaneThresholdSquared;
        int maxOutlierCount = (int)(candidates.Count * IPlane.MaxOutliersRatio);
        foreach (int i in candidates)
        {
            double dist = Vector128.Dot(allPoints[i].GetLower() - mean, normal);
            if (IPlane.Square(dist) > maxThresholdSq && --maxOutlierCount < 0)
                return false;
        }

        if (!TryCreateCore(in precision, allPoints, candidates, sum, sumSq, sumXY, out var merged))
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
        out double sumXY)
    {
        sum = Vector256<double>.Zero;
        sumSq = Vector256<double>.Zero;
        sumXY = 0;
        foreach (int i in indices)
        {
            var p = allPoints[i];
            sum += p;
            sumSq = Vector256.FusedMultiplyAdd(p, p, sumSq);
            sumXY = double.FusedMultiplyAdd(p[0], p[1], sumXY);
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

    private static int FindOutlier(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet indices,
        Vector128<double> mean,
        Vector128<double> normal)
    {
        double thresholdSq = precision.PlaneThresholdSquared;
        int outlier = -1;
        foreach (int i in indices)
        {
            double current = IPlane.Square(Vector128.Dot(allPoints[i].GetLower() - mean, normal));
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
        => new VerticalPlane(_mean, -Normal, -_axisX, PointIndices, OutlierIndices);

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

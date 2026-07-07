using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Plane;

public interface IPlane
{
    // -----------------------------------------------------------------------
    // Index-basierte Inlier/Outlier-Mengen (Phase A)
    // Jede Plane speichert, welche Indizes ins globale Punkt-Array
    // als Inlier akzeptiert bzw. als Outlier verworfen wurden.
    // Leere BitSets zeigen an, dass die Plane über den alten Span-Pfad
    // erzeugt wurde (Rückwärtskompatibilität).
    // -----------------------------------------------------------------------

    /// <summary>Indizes der Inlier-Punkte im globalen Dedup-Array.</summary>
    BitSet PointIndices { get; }

    /// <summary>Indizes der beim Fit verworfenen Outlier-Punkte.</summary>
    BitSet OutlierIndices { get; }

    public const double MaxOutliersRatio = 0.33333333333333337; // Keep at least 66% of the points for plane fitting

    Vector256<double> Normal { get; }
    double D { get; }

    IPlane Flipped();
    Vector256<double> ProjectToPlane(in Vector256<double> point, out double differenceSquared);
    Vector128<double> ProjectToLocal(in Vector256<double> point3d);
    Vector256<double> ProjectToGlobal(in Vector128<double> point2d);

    double DiHedralAngleCosTo(IPlane? other);
    double NormalDot(IPlane? other);

    double DistanceToPoint(in Vector256<double> point);

    Vector128<double>[] ProjectToLocal(ReadOnlySpan<Vector256<double>> points3d)
    {
        var points2d = new Vector128<double>[points3d.Length];
        for (int i = 0; i < points3d.Length; i++)
        {
            points2d[i] = ProjectToLocal(points3d[i]);
        }
        return points2d;
    }

    Vector256<double>[] ProjectToGlobal(ReadOnlySpan<Vector128<double>> points2d)
    {
        var points3d = new Vector256<double>[points2d.Length];
        for (int i = 0; i < points2d.Length; i++)
        {
            points3d[i] = ProjectToGlobal(points2d[i]);
        }
        return points3d;
    }

    /// <summary>
    /// BitSet-basierter TryCreate: Fit über Punkte aus <paramref name="allPoints"/>,
    /// die über <paramref name="candidateIndices"/> adressiert werden. Das übergebene
    /// BitSet bleibt unverändert (interner Clone). Die erzeugte Plane enthält gefüllte
    /// <see cref="PointIndices"/> und <see cref="OutlierIndices"/>.
    /// </summary>
    static bool TryCreate(
        PlaneKind kind,
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out IPlane? plane)
    {
        switch (kind)
        {
            case PlaneKind.Horizontal:
                if (HorizontalPlane.TryCreate(in precision, allPoints, candidateIndices, out var hp))
                {
                    plane = hp;
                    return true;
                }
                break;
            case PlaneKind.Vertical:
                if (VerticalPlane.TryCreate(in precision, allPoints, candidateIndices, out var vp))
                {
                    plane = vp;
                    return true;
                }
                break;
            default:
                if (GeneralPlane.TryCreate(in precision, allPoints, candidateIndices, out var gp))
                {
                    plane = gp;
                    return true;
                }
                break;
        }

        plane = null;
        return false;
    }

    /// <summary>
    /// BitSet-basierter TryMerge: Kandidaten sind die Union aus Inliern und Outliern
    /// beider Planes; der Refit läuft direkt auf dem Union-BitSet.
    /// Die erzeugte Plane enthält gefüllte <see cref="PointIndices"/> und
    /// <see cref="OutlierIndices"/>.
    /// </summary>
    bool TryMerge(
        in Precision precision,
        ReadOnlySpan<Vector256<double>> allPoints,
        IPlane other,
        out IPlane? mergedPlane);

    static double ComputeIntersectionQuality(
        IPlane p1, IPlane p2, IPlane p3,
        double w1, double w2, double w3)
    {
        double minW = w1 < w2 && w1 < w3 ? w1 : w2 < w3 ? w2 : w3;
        double maxW = w1 > w2 && w1 > w3 ? w1 : w2 > w3 ? w2 : w3;
        double wQuality = minW / maxW;
        double aQuality = Math.Abs(Vector256.Dot(p1.Normal, p2.Normal.CrossProduct(p3.Normal)));
        return aQuality * wQuality;
    }

    static bool ProjectToIntersectionLine(
        IPlane plane1,
        IPlane plane2,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        if (plane1 is GeneralPlane g1)
        {
            switch (plane2)
            {
                case GeneralPlane g2:
                    return ProjectToIntersectionLine(g1, g2, in originalPoint, out point, out differenceSquared);
                case VerticalPlane v2:
                    return ProjectToIntersectionLine(g1, v2, in originalPoint, out point, out differenceSquared);
                case HorizontalPlane h2:
                    return ProjectToIntersectionLine(g1, h2, in originalPoint, out point, out differenceSquared);
            }
        }
        else if (plane1 is VerticalPlane v1)
        {
            switch (plane2)
            {
                case GeneralPlane g2:
                    return ProjectToIntersectionLine(g2, v1, in originalPoint, out point, out differenceSquared);
                case VerticalPlane v2:
                    return ProjectToIntersectionLine(v2, v1, in originalPoint, out point, out differenceSquared);
                case HorizontalPlane h2:
                    return ProjectToIntersectionLine(v1, h2, in originalPoint, out point, out differenceSquared);
            }
        }
        else if (plane1 is HorizontalPlane h1)
        {
            switch (plane2)
            {
                case GeneralPlane g2:
                    return ProjectToIntersectionLine(g2, h1, in originalPoint, out point, out differenceSquared);
                case VerticalPlane v2:
                    return ProjectToIntersectionLine(v2, h1, in originalPoint, out point, out differenceSquared);
            }
        }

        // Zwei Horizontalebenen sind parallel, unbekannte Implementierungen werden nicht unterstützt
        point = originalPoint;
        differenceSquared = double.NaN;
        return false;
    }

    static bool IntersectThreePlanes(
        IPlane p1,
        IPlane p2,
        IPlane p3,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        // Nach Ebenenart ordnen (General vor Vertical vor Horizontal),
        // damit jede Kombination nur einmal behandelt werden muss.
        if (TypeRank(p1) > TypeRank(p2)) (p1, p2) = (p2, p1);
        if (TypeRank(p2) > TypeRank(p3)) (p2, p3) = (p3, p2);
        if (TypeRank(p1) > TypeRank(p2)) (p1, p2) = (p2, p1);

        if (p1 is GeneralPlane g1)
        {
            if (p2 is GeneralPlane g2)
            {
                switch (p3)
                {
                    case GeneralPlane g3:
                        return IntersectPlanes(g1, g2, g3, in originalPoint, out point, out differenceSquared);
                    case VerticalPlane v3:
                        return IntersectPlanes(g1, g2, v3, in originalPoint, out point, out differenceSquared);
                    case HorizontalPlane h3:
                        return IntersectPlanes(g1, g2, h3, in originalPoint, out point, out differenceSquared);
                }
            }
            else if (p2 is VerticalPlane v2)
            {
                switch (p3)
                {
                    case VerticalPlane v3:
                        return IntersectPlanes(g1, v2, v3, in originalPoint, out point, out differenceSquared);
                    case HorizontalPlane h3:
                        return IntersectPlanes(g1, v2, h3, in originalPoint, out point, out differenceSquared);
                }
            }
        }
        else if (p1 is VerticalPlane v1 && p2 is VerticalPlane v2b && p3 is HorizontalPlane h3b)
        {
            return IntersectPlanes(v1, v2b, h3b, in originalPoint, out point, out differenceSquared);
        }

        // Übrige Kombinationen sind singulär: drei Vertikalebenen haben keinen
        // eindeutigen Schnittpunkt, zwei Horizontalebenen sind parallel.
        point = originalPoint;
        differenceSquared = double.NaN;
        return false;
    }

    private static int TypeRank(IPlane plane)
        => plane is GeneralPlane ? 0 : plane is VerticalPlane ? 1 : 2;

    private static bool ProjectToIntersectionLine(
        GeneralPlane plane1,
        GeneralPlane plane2,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        var n1 = plane1.Normal;
        var n2 = plane2.Normal;
        var d1 = Vector256.Create(plane1.D);
        var d2 = Vector256.Create(plane2.D);

        var vRaw = n1.CrossProduct(n2);
        double vLenSq = Vector256.Dot(vRaw, vRaw);

        if (vLenSq < 1e-12)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double invVLenSq = 1.0 / vLenSq;

        var n2xv = n2.CrossProduct(vRaw);
        var vxn1 = vRaw.CrossProduct(n1);
        Vector256<double> pAnchor = Vector256.FusedMultiplyAdd(n2xv, d1, vxn1 * d2) * invVLenSq;

        double t = Vector256.Dot(vRaw, originalPoint - pAnchor) * invVLenSq;
        point = Vector256.FusedMultiplyAdd(vRaw, Vector256.Create(t), pAnchor);
        var delta = point - originalPoint;
        differenceSquared = Vector256.Dot(delta, delta);

        return true;
    }

    private static bool ProjectToIntersectionLine(
        GeneralPlane planeG,
        VerticalPlane planeV,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        const double Eps = 1e-12;

        var g = planeG.Normal;
        var v = planeV.Normal;

        double gx = g[0], gy = g[1], gz = g[2];
        double vx = v[0], vy = v[1];

        double ox = originalPoint[0], oy = originalPoint[1], oz = originalPoint[2];

        double gg = double.FusedMultiplyAdd(gx, gx, double.FusedMultiplyAdd(gy, gy, gz * gz));
        double vv = double.FusedMultiplyAdd(vx, vx, vy * vy);
        double gv = double.FusedMultiplyAdd(gx, vx, gy * vy);

        double det = double.FusedMultiplyAdd(gg, vv, -(gv * gv));
        if (Math.Abs(det) < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double rhsG = double.FusedMultiplyAdd(gx, ox, double.FusedMultiplyAdd(gy, oy, gz * oz)) - planeG.D;
        double rhsV = double.FusedMultiplyAdd(vx, ox, vy * oy) - planeV.D;

        double invDet = 1.0 / det;
        double lambdaG = double.FusedMultiplyAdd(rhsG, vv, -(rhsV * gv)) * invDet;
        double lambdaV = double.FusedMultiplyAdd(rhsV, gg, -(rhsG * gv)) * invDet;

        double x = ox - double.FusedMultiplyAdd(lambdaG, gx, lambdaV * vx);
        double y = oy - double.FusedMultiplyAdd(lambdaG, gy, lambdaV * vy);
        double z = oz - (lambdaG * gz);

        point = Vector256.Create(x, y, z, 0.0);
        differenceSquared = double.FusedMultiplyAdd(lambdaG, rhsG, lambdaV * rhsV);
        return true;
    }

    private static bool ProjectToIntersectionLine(
        VerticalPlane plane1,
        VerticalPlane plane2,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        const double Eps = 1e-12;

        var n1 = plane1.Normal;
        var n2 = plane2.Normal;

        double a1 = n1[0], b1 = n1[1];
        double a2 = n2[0], b2 = n2[1];

        double d1 = plane1.D;
        double d2 = plane2.D;

        double det = double.FusedMultiplyAdd(a1, b2, -(b1 * a2));
        if (Math.Abs(det) < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double invDet = 1.0 / det;
        double x = double.FusedMultiplyAdd(d1, b2, -(b1 * d2)) * invDet;
        double y = double.FusedMultiplyAdd(a1, d2, -(d1 * a2)) * invDet;
        double z = originalPoint[2];

        point = Vector256.Create(x, y, z, 0.0);
        double dx = x - originalPoint[0];
        double dy = y - originalPoint[1];
        differenceSquared = double.FusedMultiplyAdd(dx, dx, dy * dy);
        return true;
    }

    private static bool ProjectToIntersectionLine(
        VerticalPlane planeV,
        HorizontalPlane planeH,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        var nv = planeV.Normal;
        return ProjectToLineAtHeight(nv[0], nv[1], planeV.D, -planeH.D,
            in originalPoint, out point, out differenceSquared);
    }

    private static bool ProjectToIntersectionLine(
        GeneralPlane planeG,
        HorizontalPlane planeH,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        // In der Ebene z = const wird die allgemeine Ebene zur Geraden a*x + b*y = d.
        var ng = planeG.Normal;
        double z = -planeH.D;
        double d = double.FusedMultiplyAdd(-ng[2], z, planeG.D);
        return ProjectToLineAtHeight(ng[0], ng[1], d, z,
            in originalPoint, out point, out differenceSquared);
    }

    private static bool ProjectToLineAtHeight(
        double a, double b, double d, double z,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        const double Eps = 1e-12;

        double ox = originalPoint[0], oy = originalPoint[1];

        double denom = double.FusedMultiplyAdd(a, a, b * b);
        if (denom < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double invDenom = 1.0 / denom;
        double residual = double.FusedMultiplyAdd(a, ox, b * oy) - d;

        double x = double.FusedMultiplyAdd(-a * residual, invDenom, ox);
        double y = double.FusedMultiplyAdd(-b * residual, invDenom, oy);

        point = Vector256.Create(x, y, z, 0.0);
        double dz = z - originalPoint[2];
        differenceSquared = double.FusedMultiplyAdd(residual * residual, invDenom, dz * dz);
        return true;
    }

    private static bool IntersectPlanes(
        GeneralPlane p1,
        GeneralPlane p2,
        GeneralPlane p3,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        var n1 = p1.Normal;
        var n2 = p2.Normal;
        var n3 = p3.Normal;
        var d1 = Vector256.Create(p1.D);
        var d2 = Vector256.Create(p2.D);
        var d3 = Vector256.Create(p3.D);

        var c23 = n2.CrossProduct(n3);
        double det = Vector256.Dot(n1, c23);

        if (Math.Abs(det) < 1e-12)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        var c31 = n3.CrossProduct(n1);
        var c12 = n1.CrossProduct(n2);

        point =
            Vector256.FusedMultiplyAdd(c23, d1,
            Vector256.FusedMultiplyAdd(c31, d2, c12 * d3)) * (1.0 / det);
        var delta = point - originalPoint;
        differenceSquared = Vector256.Dot(delta, delta);

        return true;
    }

    private static bool IntersectPlanes(
        GeneralPlane pg1,
        GeneralPlane pg2,
        VerticalPlane pv,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        const double Eps = 1e-12;

        var n1 = pg1.Normal;
        var n2 = pg2.Normal;
        var nv = pv.Normal;

        double n1x = n1[0], n1y = n1[1], n1z = n1[2];
        double n2x = n2[0], n2y = n2[1], n2z = n2[2];
        double a = nv[0], b = nv[1];

        double d1 = pg1.D;
        double d2 = pg2.D;
        double dv = pv.D;

        double A = double.FusedMultiplyAdd(n2z, n1x, -(n1z * n2x));
        double B = double.FusedMultiplyAdd(n2z, n1y, -(n1z * n2y));
        double C = double.FusedMultiplyAdd(n2z, d1, -(n1z * d2));

        double det = double.FusedMultiplyAdd(A, b, -(B * a));
        if (Math.Abs(det) < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double invDet = 1.0 / det;

        double x = double.FusedMultiplyAdd(C, b, -(B * dv)) * invDet;
        double y = double.FusedMultiplyAdd(A, dv, -(C * a)) * invDet;

        double absN1z = Math.Abs(n1z);
        double absN2z = Math.Abs(n2z);

        double z;
        if (absN1z >= absN2z)
        {
            if (absN1z < Eps)
            {
                point = default;
                differenceSquared = double.NaN;
                return false;
            }
            double rhs = double.FusedMultiplyAdd(n1x, x, n1y * y);
            z = (d1 - rhs) / n1z;
        }
        else
        {
            if (absN2z < Eps)
            {
                point = default;
                differenceSquared = double.NaN;
                return false;
            }
            double rhs = double.FusedMultiplyAdd(n2x, x, n2y * y);
            z = (d2 - rhs) / n2z;
        }

        point = Vector256.Create(x, y, z, 0.0);
        double dx = x - originalPoint[0];
        double dy = y - originalPoint[1];
        double dz = z - originalPoint[2];
        differenceSquared = double.FusedMultiplyAdd(dx, dx, double.FusedMultiplyAdd(dy, dy, dz * dz));
        return true;
    }

    private static bool IntersectPlanes(
        GeneralPlane pg,
        VerticalPlane pv1,
        VerticalPlane pv2,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        const double Eps = 1e-12;

        var ng = pg.Normal;
        var n1 = pv1.Normal;
        var n2 = pv2.Normal;

        double gx = ng[0], gy = ng[1], gz = ng[2];
        double a1 = n1[0], b1 = n1[1];
        double a2 = n2[0], b2 = n2[1];

        double dg = pg.D;
        double d1 = pv1.D;
        double d2 = pv2.D;

        double det = double.FusedMultiplyAdd(a1, b2, -(b1 * a2));
        if (Math.Abs(det) < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        if (Math.Abs(gz) < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double invDet = 1.0 / det;

        double x = double.FusedMultiplyAdd(d1, b2, -(b1 * d2)) * invDet;
        double y = double.FusedMultiplyAdd(a1, d2, -(d1 * a2)) * invDet;

        double rhs = double.FusedMultiplyAdd(gx, x, gy * y);
        double z = (dg - rhs) / gz;

        point = Vector256.Create(x, y, z, 0.0);
        double dx = x - originalPoint[0];
        double dy = y - originalPoint[1];
        double dz = z - originalPoint[2];
        differenceSquared = double.FusedMultiplyAdd(dx, dx, double.FusedMultiplyAdd(dy, dy, dz * dz));
        return true;
    }

    private static bool IntersectPlanes(
        VerticalPlane pv1,
        VerticalPlane pv2,
        HorizontalPlane ph,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        var n1 = pv1.Normal;
        var n2 = pv2.Normal;
        return IntersectLinesAtHeight(
            n1[0], n1[1], pv1.D,
            n2[0], n2[1], pv2.D,
            -ph.D, in originalPoint, out point, out differenceSquared);
    }

    private static bool IntersectPlanes(
        GeneralPlane pg1,
        GeneralPlane pg2,
        HorizontalPlane ph,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        var n1 = pg1.Normal;
        var n2 = pg2.Normal;
        double z = -ph.D;
        return IntersectLinesAtHeight(
            n1[0], n1[1], double.FusedMultiplyAdd(-n1[2], z, pg1.D),
            n2[0], n2[1], double.FusedMultiplyAdd(-n2[2], z, pg2.D),
            z, in originalPoint, out point, out differenceSquared);
    }

    private static bool IntersectPlanes(
        GeneralPlane pg,
        VerticalPlane pv,
        HorizontalPlane ph,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        var ng = pg.Normal;
        var nv = pv.Normal;
        double z = -ph.D;
        return IntersectLinesAtHeight(
            ng[0], ng[1], double.FusedMultiplyAdd(-ng[2], z, pg.D),
            nv[0], nv[1], pv.D,
            z, in originalPoint, out point, out differenceSquared);
    }

    /// <summary>
    /// Schneidet zwei Geraden a*x + b*y = d in der Horizontalebene z = const.
    /// </summary>
    private static bool IntersectLinesAtHeight(
        double a1, double b1, double d1,
        double a2, double b2, double d2,
        double z,
        in Vector256<double> originalPoint,
        out Vector256<double> point,
        out double differenceSquared)
    {
        const double Eps = 1e-12;

        double det = double.FusedMultiplyAdd(a1, b2, -(b1 * a2));
        if (Math.Abs(det) < Eps)
        {
            point = default;
            differenceSquared = double.NaN;
            return false;
        }

        double invDet = 1.0 / det;
        double x = double.FusedMultiplyAdd(d1, b2, -(b1 * d2)) * invDet;
        double y = double.FusedMultiplyAdd(a1, d2, -(d1 * a2)) * invDet;

        point = Vector256.Create(x, y, z, 0.0);
        double dx = x - originalPoint[0];
        double dy = y - originalPoint[1];
        double dz = z - originalPoint[2];
        differenceSquared = double.FusedMultiplyAdd(dx, dx, double.FusedMultiplyAdd(dy, dy, dz * dz));
        return true;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static double Square(double value) => value * value;
}

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

public static class VectorExtensions
{
    public const double MaxExact = 9007199254740992; // double.ScaleB(1, 53);
    public const double MaxExactSqrtHalf = 47453132.81212578;
    public const double EPS = 2.220446049250313E-16; // double.ScaleB(1, -52);

    public static readonly Vector128<long> MaskXX = Vector128.Create(0L, 0L);
    public static readonly Vector128<long> MaskYY = Vector128.Create(1L, 1L);
    public static readonly Vector128<long> MaskYX = Vector128.Create(1L, 0L);
    public static readonly Vector128<double> SignMP = Vector128.Create(-1.0, 1.0);
    public static readonly Vector128<double> SignPM = Vector128.Create(1.0, -1.0);

    public static readonly Vector128<double> SignFlipX = Vector128.Create(0x8000000000000000L, 0L).AsDouble();
    public static readonly Vector128<double> SignFlipY = Vector128.Create(0L, 0x8000000000000000L).AsDouble();

    public static readonly Vector256<long> SwapPairs = Vector256.Create(1L, 0L, 3L, 2L);
    public static readonly Vector256<double> SignAltPM = Vector256.Create(1.0, -1.0, 1.0, -1.0);

    public static readonly Vector256<double> FilterXYZ0 = Vector256.Create(1d, 1d, 1d, 0d);

    public static readonly Vector256<long> MaskXXYW = Vector256.Create(0L, 0L, 1L, 3L);
    public static readonly Vector256<long> MaskYZZW = Vector256.Create(1L, 2L, 2L, 3L);

    public static readonly Vector256<long> MaskYZXW = Vector256.Create(1L, 2L, 0L, 3L);
    public static readonly Vector256<long> MaskZXYW = Vector256.Create(2L, 0L, 1L, 3L);

    public static readonly Vector256<double> UnitZ = Vector256.Create(0, 0, 1.0, 0);
    public static readonly Vector256<double> NegUnitZ = Vector256.Create(0, 0, -1.0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double X(this Vector128<double> v) => v.GetElement(0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Y(this Vector128<double> v) => v.GetElement(1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double X(this Vector256<double> v) => v.GetElement(0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Y(this Vector256<double> v) => v.GetElement(1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Z(this Vector256<double> v) => v.GetElement(2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long X(this Vector128<long> v) => v.GetElement(0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Y(this Vector128<long> v) => v.GetElement(1);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<long> ToIntegerGrid(
        this Vector128<double> globalPoint,
        Vector128<double> min,
        Vector128<double> scaleToInteger)
    {
        Vector128<double> local = globalPoint - min;
        Vector128<double> scaled = local * scaleToInteger;
        Vector128<double> rounded = Vector128.Round(scaled);
        return Vector128.ConvertToInt64(rounded);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> ToGlobalDouble(
        this Vector128<long> integerPoint,
        Vector128<double> min,
        Vector128<double> scaleToDouble)
    {
        Vector128<double> localDouble = Vector128.ConvertToDouble(integerPoint);
        return Vector128.FusedMultiplyAdd(localDouble, scaleToDouble, min);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> ToGlobalDouble(
        this Vector128<double> localPoint,
        Vector128<double> min,
        Vector128<double> scaleToDouble)
    {
        return Vector128.FusedMultiplyAdd(localPoint, scaleToDouble, min);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static long Determinant(Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        Vector128<long> ab = b - a;
        Vector128<long> ac = c - a;
        Vector128<long> acShuffled = Vector128.Shuffle(ac, MaskYX);
        Vector128<long> products = ab * acShuffled;
        return products.GetElement(0) - products.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool IsCCW(Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        Vector128<long> ab = b - a;
        Vector128<long> ac = c - a;
        Vector128<long> acShuffled = Vector128.Shuffle(ac, MaskYX);
        Vector128<long> products = ab * acShuffled;
        return products.GetElement(0) > products.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int DeterminantSign(Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        Vector128<long> ab = b - a;
        Vector128<long> ac = c - a;
        Vector128<long> acShuffled = Vector128.Shuffle(ac, MaskYX);
        Vector128<long> products = ab * acShuffled;
        return products.GetElement(0).CompareTo(products.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool OtherCrossesLine(Vector128<long> src, Vector128<long> tgt, Vector128<long> otherSrc, Vector128<long> otherTgt)
    {
        if (Vector128.Equals(src, otherSrc).ExtractMostSignificantBits() == 0b11 ||
            Vector128.Equals(src, otherTgt).ExtractMostSignificantBits() == 0b11 ||
            Vector128.Equals(tgt, otherSrc).ExtractMostSignificantBits() == 0b11 ||
            Vector128.Equals(tgt, otherTgt).ExtractMostSignificantBits() == 0b11)
        {
            return false;
        }

        Vector128<long> edge1 = tgt - src;
        Vector128<long> edge2 = otherTgt - otherSrc;

        Vector128<long> edge1Shuffled = Vector128.Shuffle(edge1, MaskYX);
        Vector128<long> edge2Shuffled = Vector128.Shuffle(edge2, MaskYX);

        Vector128<long> toOtherSrc = otherSrc - src;
        Vector128<long> toOtherTgt = otherTgt - src;
        Vector128<long> toSrc = src - otherSrc;
        Vector128<long> toTgt = tgt - otherSrc;

        Vector128<long> prodSrc = edge1Shuffled * toOtherSrc;
        Vector128<long> prodTgt = edge1Shuffled * toOtherTgt;
        Vector128<long> prodOtherSrc = edge2Shuffled * toSrc;
        Vector128<long> prodOtherTgt = edge2Shuffled * toTgt;

        long det1 = prodSrc.GetElement(1) - prodSrc.GetElement(0);
        long det2 = prodTgt.GetElement(1) - prodTgt.GetElement(0);
        long det3 = prodOtherSrc.GetElement(1) - prodOtherSrc.GetElement(0);
        long det4 = prodOtherTgt.GetElement(1) - prodOtherTgt.GetElement(0);

        bool side1 = ((det1 ^ det2) < 0) ||
                     (det1 == 0 && IsPointOnSegment(src, tgt, otherSrc)) ||
                     (det2 == 0 && IsPointOnSegment(src, tgt, otherTgt));

        bool side2 = (det3 ^ det4) < 0;

        return side1 && side2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool IsPointOnSegment(Vector128<long> p1, Vector128<long> p2, Vector128<long> p)
    {
        Vector128<long> min = Vector128.Min(p1, p2);
        Vector128<long> max = Vector128.Max(p1, p2);

        var geqMin = ~Vector128.LessThan(p, min);
        var leqMax = ~Vector128.GreaterThan(p, max);

        return (geqMin & leqMax).ExtractMostSignificantBits() == 0b11;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool IsCollinearWith(Vector128<long> aSrc, Vector128<long> aTgt, Vector128<long> bSrc, Vector128<long> bTgt)
    {
        Vector128<long> edgeA = aTgt - aSrc;
        Vector128<long> edgeAShuffled = Vector128.Shuffle(edgeA, MaskYX);

        Vector128<long> toBSrc = bSrc - aSrc;
        Vector128<long> toBTgt = bTgt - aSrc;

        Vector128<long> prodSrc = edgeAShuffled * toBSrc;
        Vector128<long> prodTgt = edgeAShuffled * toBTgt;

        bool srcIsCollinear = prodSrc.GetElement(0) == prodSrc.GetElement(1);
        bool tgtIsCollinear = prodTgt.GetElement(0) == prodTgt.GetElement(1);

        return srcIsCollinear && tgtIsCollinear;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int GetOrientation(
        Vector128<long> aSrc, Vector128<long> aTgt,
        Vector128<long> bSrc, Vector128<long> bTgt,
        out bool sameDirection)
    {
        Vector128<long> v1 = aTgt - aSrc;
        Vector128<long> v2 = bTgt - bSrc;

        Vector128<long> dotProducts = v1 * v2;
        sameDirection = dotProducts.GetElement(0) > -dotProducts.GetElement(1);

        Vector128<long> v2Shuffled = Vector128.Shuffle(v2, MaskYX);
        Vector128<long> crossProducts = v1 * v2Shuffled;

        return crossProducts.GetElement(0).CompareTo(crossProducts.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool Intersect(
        Vector128<long> aSrc, Vector128<long> aTgt,
        Vector128<long> bSrc, Vector128<long> bTgt,
        out Fraction posA, out Fraction posB)
    {
        Vector128<long> dA = aTgt - aSrc;
        Vector128<long> dB = bTgt - bSrc;
        Vector128<long> dS = bSrc - aSrc;

        Vector128<long> dAShuffled = Vector128.Shuffle(dA, MaskYX);
        Vector128<long> dBShuffled = Vector128.Shuffle(dB, MaskYX);

        Vector128<long> prodDet = dBShuffled * dA;
        Vector128<long> prodNumA = dBShuffled * dS;
        Vector128<long> prodNumB = dAShuffled * dS;

        long det = prodDet.GetElement(1) - prodDet.GetElement(0);
        long numA = prodNumA.GetElement(1) - prodNumA.GetElement(0);
        long numB = prodNumB.GetElement(1) - prodNumB.GetElement(0);

        if (det == 0)
        {
            posA = default;
            posB = default;
            return false;
        }

        long signMask = (det >> 63) | 1;

        det *= signMask;
        numA *= signMask;
        numB *= signMask;

        bool validA = Fraction.Create(numA, det, out posA);
        bool validB = Fraction.Create(numB, det, out posB);

        return validA && validB;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool MustFlipDelaunay(this Vector128<long> p, Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        // 1. Relative Koordinaten berechnen
        Vector128<long> ad = a - p;
        Vector128<long> bd = b - p;
        Vector128<long> cd = c - p;

        // Längen komponentenweise in Int128 überführen (Überlaufsicher)
        Int128 lenA = (Int128)Vector128.Dot(ad, ad);
        Int128 lenB = (Int128)Vector128.Dot(bd, bd);
        Int128 lenC = (Int128)Vector128.Dot(cd, cd);

        var cdShuffled = Vector128.Shuffle(cd, MaskYX);
        var bdShuffled = Vector128.Shuffle(bd, MaskYX);

        var prodac = ad * cdShuffled;
        var prodbc = bd * cdShuffled;
        var prodab = ad * bdShuffled;

        Int128 minorA = (Int128)prodbc[0] - prodbc[1];
        Int128 minorB = (Int128)prodac[0] - prodac[1];
        Int128 minorC = (Int128)prodab[0] - prodab[1];

        // 5. Finale 3x3 Determinante berechnen (Komplett im Int128 Raum)
        //Int128 det = (lenA * minorA) - (lenB * minorB) + (lenC * minorC);
        //return det > 0;
		var pos = (lenA * minorA) + (lenC * minorC);
		var neg = lenB * minorB;
		return pos > neg;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool PositionOf(this Vector128<long> p, Vector128<long> src, Vector128<long> tgt, out Fraction position)
    {
        if (p == src)
        {
            position = Fraction.Zero;
            return true;
        }
        if (p == tgt)
        {
            position = Fraction.One;
            return true;
        }

        Vector128<long> dEdge = tgt - src;
        Vector128<long> dPt = p - src;

        Vector128<long> absEdge = Vector128.Abs(dEdge);
        long absDx = absEdge.GetElement(0);
        long absDy = absEdge.GetElement(1);

        long num, den;

        if (absDx >= absDy)
        {
            num = dPt.GetElement(0);
            den = dEdge.GetElement(0);
        }
        else
        {
            num = dPt.GetElement(1);
            den = dEdge.GetElement(1);
        }

        long signMask = (den >> 63) | 1;
        num *= signMask;
        den *= signMask;

        return Fraction.Create(num, den, out position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Dot(this Vector128<double> v) => Vector128.Dot(v, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Dot(this Vector128<long> v) => Vector128.Dot(v, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Dot(this Vector256<double> v)
    {
        var v3d = v.WithElement(3, 0.0);
        return Vector256.Dot(v3d, v3d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector256<double> CrossProduct(this Vector256<double> a, Vector256<double> b)
    {
        Vector256<double> aLeft = Vector256.Shuffle(a, MaskYZXW);
        Vector256<double> bLeft = Vector256.Shuffle(b, MaskZXYW);
        Vector256<double> leftRegister = aLeft * bLeft;

        Vector256<double> aRight = Vector256.Shuffle(a, MaskZXYW);
        Vector256<double> bRight = Vector256.Shuffle(b, MaskYZXW);

        return Vector256.FusedMultiplyAdd(aRight, -bRight, leftRegister);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Normalize(long x, long y, out double length)
    {
        long absX = Math.Abs(x);
        long absY = Math.Abs(y);
        double invLen, l;
        if (absX < absY)
        {
            if (absX == 0)
            {
                if (absY == 0)
                {
                    length = 0;
                    return Vector128<double>.Zero;
                }
                length = absY;
                return Vector128.Create(0d, Math.Sign(y));
            }
            if (absY < MaxExactSqrtHalf)
            {
                length = Math.Sqrt((double)((x * x) + (y * y)));
                invLen = 1d / length;
                return Vector128.Create(x * invLen, y * invLen);
            }
            double xd = (double)x / absY;
            l = Math.Sqrt(1d + (xd * xd));
            length = l * absY;
            invLen = 1d / l;
            return Vector128.Create(x * invLen, Math.CopySign(invLen, y));
        }
        if (absY == 0)
        {
            if (absX == 0)
            {
                length = 0;
                return Vector128<double>.Zero;
            }
            length = absX;
            return Vector128.Create(Math.Sign(x), 0d);
        }
        if (absX < MaxExactSqrtHalf)
        {
            length = Math.Sqrt((double)((x * x) + (y * y)));
            invLen = 1d / length;
            return Vector128.Create(x * invLen, y * invLen);
        }
        y /= absX;
        l = Math.Sqrt(1d + (y * y));
        length = l * absX;
        invLen = 1d / l;
        return Vector128.Create(Math.CopySign(invLen, x), y * invLen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Normalize(double x, double y, out double length)
    {
        double absX = Math.Abs(x);
        double absY = Math.Abs(y);

        if (absX < absY)
        {
            if (absX < 1e-28)
            {
                if (absY < 1e-28)
                {
                    length = 0;
                    return Vector128<double>.Zero;
                }
                length = absY;
                return Vector128.Create(0d, Math.Sign(y));
            }
            x /= absY;
            double l = Math.Sqrt(1d + (x * x));
            length = l * absY;
            double invLen = 1d / l;
            return Vector128.Create(x * invLen, Math.CopySign(invLen, y));
        }
        else
        {
            if (absY < 1e-28)
            {
                if (absX < 1e-28)
                {
                    length = 0;
                    return Vector128<double>.Zero;
                }
                length = absX;
                return Vector128.Create(Math.Sign(x), 0d);
            }
            y /= absX;
            double l = Math.Sqrt(1d + (y * y));
            length = l * absX;
            double invLen = 1d / l;
            return Vector128.Create(Math.CopySign(invLen, x), y * invLen);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector256<double> Normalize(double x, double y, double z, out double length)
    {
        double absX = Math.Abs(x);
        double absY = Math.Abs(y);
        double absZ = Math.Abs(z);

        if (absX < 1e-28 && absY < 1e-28 && absZ < 1e-28)
        {
            length = 0.0;
            return Vector256<double>.Zero;
        }

        if (absX >= absY && absX >= absZ)
        {
            if (absY < 1e-28) y = 0.0;
            if (absZ < 1e-28) z = 0.0;

            y /= absX;
            z /= absX;

            double l = Math.Sqrt(1.0 + (y * y) + (z * z));
            length = l * absX;

            double invLen = 1.0 / l;
            return Vector256.Create(Math.CopySign(invLen, x), y * invLen, z * invLen, 0.0);
        }
        else if (absY >= absX && absY >= absZ)
        {
            if (absX < 1e-28) x = 0.0;
            if (absZ < 1e-28) z = 0.0;

            x /= absY;
            z /= absY;

            double l = Math.Sqrt((x * x) + 1.0 + (z * z));
            length = l * absY;

            double invLen = 1.0 / l;
            return Vector256.Create(x * invLen, Math.CopySign(invLen, y), z * invLen, 0.0);
        }
        else
        {
            if (absX < 1e-28) x = 0.0;
            if (absY < 1e-28) y = 0.0;

            x /= absZ;
            y /= absZ;

            double l = Math.Sqrt((x * x) + (y * y) + 1.0);
            length = l * absZ;

            double invLen = 1.0 / l;
            return Vector256.Create(x * invLen, y * invLen, Math.CopySign(invLen, z), 0.0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector256<double> Normalize(this Vector256<double> v) => Normalize(v[0], v[1], v[2], out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector256<double> Normalize(this Vector256<double> v, out double length) => Normalize(v[0], v[1], v[2], out length);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Normalize(this Vector128<double> v) => Normalize(v[0], v[1], out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Normalize(this Vector128<double> v, out double length) => Normalize(v[0], v[1], out length);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Normalize(this Vector128<long> v) => Normalize(v[0], v[1], out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Normalize(this Vector128<long> v, out double length) => Normalize(v[0], v[1], out length);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double Area2(this Vector128<double> a, Vector128<double> b)
    {
        Vector128<double> bShuffled = Vector128.Shuffle(b, MaskYX);
        Vector128<double> products = a * bShuffled;
        Vector128<double> preparedForSum = products ^ SignFlipY;
        return Vector128.Sum(preparedForSum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Perp(this Vector128<double> v)
    {
        Vector128<double> shuffled = Vector128.Shuffle(v, MaskYX);
        return shuffled ^ SignFlipX;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static void CreateOrthonormalBasis(
        this Vector256<double> n,
        out Vector256<double> u,
        out Vector256<double> v)
    {
        double z = n.GetElement(2);
        double sign = Math.CopySign(1.0, z);

        double a = -1.0 / (sign + z);
        double b = n.GetElement(0) * n.GetElement(1) * a;

        u = Vector256.Create(
            double.FusedMultiplyAdd(sign * n.GetElement(0), n.GetElement(0) * a, 1.0),
            sign * b,
            -sign * n.GetElement(0),
            0.0
        );

        v = Vector256.Create(
            b,
            double.FusedMultiplyAdd(n.GetElement(1), n.GetElement(1) * a, sign),
            -n.GetElement(1),
            0.0
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CalculatePolygonArea(ReadOnlySpan<Vector256<double>> points, Vector256<double> normal)
    {
        if (points.Length < 3) return 0.0;

        // 1. Dominante Achse der Normale bestimmen (Größter Absolutwert)
        double nx = Math.Abs(normal[0]);
        double ny = Math.Abs(normal[1]);
        double nz = Math.Abs(normal[2]);

        double area2D = 0.0;
        int prev = points.Length - 1;

        // 2. Fallunterscheidung nach dominanter Achse (Projektion auf Koordinatenebene)
        if (nz >= nx && nz >= ny)
        {
            // Projektion auf die X-Y Ebene (Z wird ignoriert)
            // Gaußsche Trapezformel: Sum( X_i * Y_{i+1} - X_{i+1} * Y_i )
            for (int i = 0; i < points.Length; i++)
            {
                var pPrev = points[prev];
                var pCurrent = points[i];
                area2D += (pPrev[0] * pCurrent[1]) - (pCurrent[0] * pPrev[1]);
                prev = i;
            }
            // Zurück-Projektion auf 3D über die Z-Komponente der Normale
            return 0.5 * Math.Abs(area2D) / nz;
        }
        else if (ny >= nx)
        {
            // Projektion auf die X-Z Ebene (Y wird ignoriert)
            for (int i = 0; i < points.Length; i++)
            {
                var pPrev = points[prev];
                var pCurrent = points[i];
                area2D += (pPrev[2] * pCurrent[0]) - (pCurrent[2] * pPrev[0]);
                prev = i;
            }
            return 0.5 * Math.Abs(area2D) / ny;
        }
        else
        {
            // Projektion auf die Y-Z Ebene (X wird ignoriert)
            for (int i = 0; i < points.Length; i++)
            {
                var pPrev = points[prev];
                var pCurrent = points[i];
                area2D += (pPrev[1] * pCurrent[2]) - (pCurrent[1] * pPrev[2]);
                prev = i;
            }
            return 0.5 * Math.Abs(area2D) / nx;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool Lesser(this Vector128<double> v, Vector128<double> other)
    {
        Vector128<double> lt = Vector128.LessThan(v, other);
        Vector128<double> eq = Vector128.Equals(v, other);

        long xLessThan = lt.AsInt64().GetElement(0);
        long xEquals = eq.AsInt64().GetElement(0);
        long yLessThan = lt.AsInt64().GetElement(1);

        return xLessThan < 0 || ((xEquals & yLessThan) < 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool Lesser(this Vector128<long> v, Vector128<long> other)
    {
        Vector128<long> lt = Vector128.LessThan(v, other);
        Vector128<long> eq = Vector128.Equals(v, other);

        long xLessThan = lt.GetElement(0);
        long xEquals = eq.GetElement(0);
        long yLessThan = lt.GetElement(1);

        return xLessThan < 0 || ((xEquals & yLessThan) < 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int FindDeterministicStartVertex(in Precision precision, double scaleToInteger, ReadOnlySpan<Vector128<long>> gridPoints)
    {
        int count = gridPoints.Length;
        if (count < 3) return 0;

        int candidateIdx = 0;
        for (int i = 1; i < count; i++)
        {
            if (gridPoints[i].Lesser(gridPoints[candidateIdx]))
            {
                candidateIdx = i;
            }
        }

        long minX = gridPoints[candidateIdx].X();
        long maxThresholdX = minX + (long)Math.Ceiling(precision.PointThreshold * scaleToInteger);

        int bestCornerIdx = candidateIdx;
        double maxCurvature = double.MaxValue;

        var pPrev = gridPoints[^2];
        var pCur = gridPoints[^1];
        for (int i = 0; i < count; i++)
        {
            var pNext = gridPoints[i];
            if (pCur.X() <= maxThresholdX)
            {
                var vIn = pCur - pPrev;
                var vOut = pNext - pCur;

                long lenInSq = Vector128.Dot(vIn, vIn);
                long lenOutSq = Vector128.Dot(vOut, vOut);

                if (lenInSq > 0 && lenOutSq > 0)
                {
                    long dot = Vector128.Dot(vIn, vOut);
                    double cosAlpha = dot / Math.Sqrt((double)lenInSq * (double)lenOutSq);
                    double curvatureScore = cosAlpha * cosAlpha;

                    if (curvatureScore < maxCurvature)
                    {
                        maxCurvature = curvatureScore;
                        bestCornerIdx = (i + count - 1) % count;
                    }
                }
            }
            pPrev = pCur;
            pCur = pNext;
        }

        return bestCornerIdx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int FindDeterministicStartVertex(in Precision precision, ReadOnlySpan<Vector128<double>> points)
    {
        int count = points.Length;
        if (count < 3)
        {
            return 0;
        }

        int candidateIdx = 0;
        for (int i = 1; i < count; i++)
        {
            if (points[i].Lesser(points[candidateIdx]))
            {
                candidateIdx = i;
            }
        }

        double minX = points[candidateIdx].GetElement(0);
        double maxThresholdX = minX + precision.PointThreshold;

        int bestCornerIdx = candidateIdx;
        double maxCurvature = double.MaxValue;

        var pPrev = points[^2];
        var pCur = points[^1];
        for (int i = 0; i < count; i++)
        {
            var pNext = points[i];
            if (pCur.X() <= maxThresholdX)
            {
                var vIn = pCur - pPrev;
                var vOut = pNext - pCur;

                double lenInSq = Vector128.Dot(vIn, vIn);
                double lenOutSq = Vector128.Dot(vOut, vOut);

                if (lenInSq > 1e-20 && lenOutSq > 1e-20)
                {
                    double dot = Vector128.Dot(vIn, vOut);
                    double cosAlpha = dot / Math.Sqrt(lenInSq * lenOutSq);
                    double curvatureScore = cosAlpha * cosAlpha;

                    if (curvatureScore < maxCurvature)
                    {
                        maxCurvature = curvatureScore;
                        bestCornerIdx = (i + count - 1) % count;
                    }
                }
            }
            pPrev = pCur;
            pCur = pNext;
        }

        return bestCornerIdx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool CleanPolygonContourExact<TData>(
        in Precision precision,
        Span<Vector128<double>> source,
        Span<TData> sourceData,
        Span<Vector128<double>> target,
        Span<TData> targetData,
        out int finalCount,
        out double area2)
    {
        int originalCount = source.Length;
        if (originalCount < 3)
        {
            finalCount = 0;
            area2 = double.NaN;
            return false;
        }

        int startIdx = FindDeterministicStartVertex(precision, source);
        if (startIdx != 0)
        {
            source[..startIdx].Reverse();
            source[startIdx..].Reverse();
            source.Reverse();
            sourceData[..startIdx].Reverse();
            sourceData[startIdx..].Reverse();
            sourceData.Reverse();
        }

        double distThresholdSq = precision.PointThresholdSquared;
        double maxDistanceToEdge = precision.PointThreshold;

        target[0] = source[0];
        targetData[0] = sourceData[0];

        int lastIdx = 0;
        int lineStartIdx = 0;

        for (int i = 1; i < originalCount; i++)
        {
            var current2d = source[i];
            var lastValid2d = target[lastIdx];

            var diff2d = current2d - lastValid2d;
            if (Vector128.Dot(diff2d, diff2d) <= distThresholdSq)
            {
                continue;
            }

            if (lastIdx > lineStartIdx)
            {
                var p0_2d = target[lineStartIdx];
                var p1_2d = lastValid2d;

                var edgeVec2d = current2d - p0_2d;
                double edgeLengthSq = Vector128.Dot(edgeVec2d, edgeVec2d);

                if (edgeLengthSq > 1e-20)
                {
                    double doubleArea = edgeVec2d.Area2(p1_2d - p0_2d);
                    double distance = Math.Abs(doubleArea) / Math.Sqrt(edgeLengthSq);

                    if (distance <= maxDistanceToEdge)
                    {
                        target[lastIdx] = current2d;
                        targetData[lastIdx] = sourceData[i];
                        continue;
                    }
                }
            }

            lastIdx++;
            target[lastIdx] = current2d;
            targetData[lastIdx] = sourceData[i];

            lineStartIdx = lastIdx - 1;
        }

        finalCount = lastIdx + 1;

        if (finalCount >= 3)
        {
            var pStart = target[0];
            var pLast = target[finalCount - 1];
            var pPrev = target[finalCount - 2];

            var finalEdgeVec = pStart - pPrev;
            double finalEdgeLengthSq = Vector128.Dot(finalEdgeVec, finalEdgeVec);

            if (finalEdgeLengthSq > 1e-20)
            {
                double finalDoubleArea = finalEdgeVec.Area2(pLast - pPrev);
                double finalDistance = Math.Abs(finalDoubleArea) / Math.Sqrt(finalEdgeLengthSq);

                if (finalDistance <= maxDistanceToEdge)
                {
                    finalCount--;
                }
            }
        }

        if (finalCount >= 3)
        {
            area2 = 0.0;
            for (int i = 0; i < finalCount - 1; i++)
            {
                area2 += target[i].Area2(target[i + 1]);
            }
            area2 += target[finalCount - 1].Area2(target[0]);
            return true;
        }

        area2 = double.NaN;
        return false;
    }

    public static Vector256<double>[] DeduplicatePoints(
        this ReadOnlySpan<Vector256<double>> inputPoints,
        in Precision precision,
        out int[] mapping,
        int gridSplitCount = 300)
    {
        int originalCount = inputPoints.Length;
        if (originalCount == 0)
        {
            mapping = [];
            return [];
        }

        mapping = new int[originalCount];
        for (int i = 0; i < originalCount; i++)
        {
            mapping[i] = i;
        }

        if (originalCount < 2)
        {
            return inputPoints.ToArray();
        }

        var currentPoints = inputPoints.ToArray();

        while (true)
        {
            int vertexCount = currentPoints.Length;
            if (vertexCount < 2)
            {
                return currentPoints;
            }

            double thresholdSq = precision.PointThresholdSquared;
            int[] parents = new int[vertexCount];
            int[] sizes = new int[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                parents[i] = i;
                sizes[i] = 1;
            }

            if (vertexCount <= gridSplitCount)
            {
                FindClustersExact(currentPoints, parents, sizes, thresholdSq);
            }
            else
            {
                double invThreshold = 1.0 / precision.PointThreshold;
                FindClustersExact(currentPoints, parents, sizes, thresholdSq, invThreshold, vertexCount);
            }

            int[] currentToNext = new int[vertexCount];
            Array.Fill(currentToNext, -1);
            var sums = new Vector256<double>[vertexCount];
            var counts = new int[vertexCount];
            int deduplicatedCount = 0;

            for (int i = 0; i < vertexCount; i++)
            {
                int root = FindRoot(parents, i);
                if (currentToNext[root] < 0)
                {
                    currentToNext[root] = deduplicatedCount++;
                }

                sums[root] += currentPoints[i];
                counts[root]++;
                currentToNext[i] = currentToNext[root];
            }

            if (deduplicatedCount == vertexCount)
            {
                return currentPoints;
            }

            var nextPoints = new Vector256<double>[deduplicatedCount];
            for (int i = 0; i < vertexCount; i++)
            {
                if (counts[i] == 0)
                {
                    continue;
                }

                nextPoints[currentToNext[i]] = sums[i] / Vector256.Create((double)counts[i]);
            }

            for (int i = 0; i < mapping.Length; i++)
            {
                mapping[i] = currentToNext[mapping[i]];
            }

            currentPoints = nextPoints;
        }
    }

    public static Vector128<double>[] DeduplicatePoints(
        this ReadOnlySpan<Vector128<double>> inputPoints,
        in Precision precision,
        out int[] mapping)
    {
        int originalCount = inputPoints.Length;
        if (originalCount == 0)
        {
            mapping = [];
            return [];
        }

        mapping = new int[originalCount];
        for (int i = 0; i < originalCount; i++)
        {
            mapping[i] = i;
        }

        if (originalCount < 2)
        {
            return inputPoints.ToArray();
        }

        var currentPoints = inputPoints.ToArray();

        while (true)
        {
            int vertexCount = currentPoints.Length;
            if (vertexCount < 2)
            {
                return currentPoints;
            }

            double thresholdSq = precision.PointThresholdSquared;
            int[] parents = new int[vertexCount];
            int[] sizes = new int[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                parents[i] = i;
                sizes[i] = 1;
            }

            FindClustersExact(currentPoints, parents, sizes, thresholdSq);

            int[] currentToNext = new int[vertexCount];
            Array.Fill(currentToNext, -1);
            var sums = new Vector128<double>[vertexCount];
            var counts = new int[vertexCount];
            int deduplicatedCount = 0;

            for (int i = 0; i < vertexCount; i++)
            {
                int root = FindRoot(parents, i);
                if (currentToNext[root] < 0)
                {
                    currentToNext[root] = deduplicatedCount++;
                }

                sums[root] += currentPoints[i];
                counts[root]++;
                currentToNext[i] = currentToNext[root];
            }

            if (deduplicatedCount == vertexCount)
            {
                return currentPoints;
            }

            var nextPoints = new Vector128<double>[deduplicatedCount];
            for (int i = 0; i < vertexCount; i++)
            {
                if (counts[i] == 0)
                {
                    continue;
                }

                nextPoints[currentToNext[i]] = sums[i] / Vector128.Create((double)counts[i]);
            }

            for (int i = 0; i < mapping.Length; i++)
            {
                mapping[i] = currentToNext[mapping[i]];
            }

            currentPoints = nextPoints;
        }
    }

    private static void FindClustersExact(
        ReadOnlySpan<Vector256<double>> points,
        int[] parents,
        int[] sizes,
        double thresholdSq)
    {
        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            for (int j = 0; j < i; j++)
            {
                var diff = p - points[j];
                if (Vector256.Dot(diff, diff) <= thresholdSq)
                {
                    Union(parents, sizes, i, j);
                }
            }
        }
    }

    private static void FindClustersExact(
        ReadOnlySpan<Vector256<double>> points,
        int[] parents,
        int[] sizes,
        double thresholdSq,
        double invThreshold,
        int pointCount)
    {
        int[] heads = new int[pointCount];
        int[] next = new int[pointCount];
        int[] seen = new int[pointCount];
        Array.Fill(heads, -1);
        var scale = Vector256.Create(invThreshold);
        int stamp = 0;

        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            FindInGrid(points, i, p, thresholdSq, scale, parents, sizes, heads, next, seen, ++stamp, pointCount);
            AddToGrid(i, p, scale, heads, next, pointCount);
        }
    }

    private static void FindClustersExact(
        ReadOnlySpan<Vector128<double>> points,
        int[] parents,
        int[] sizes,
        double thresholdSq)
    {
        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            for (int j = 0; j < i; j++)
            {
                var diff = p - points[j];
                if (Vector128.Dot(diff, diff) <= thresholdSq)
                {
                    Union(parents, sizes, i, j);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindRoot(int[] parents, int index)
    {
        while (parents[index] != index)
        {
            parents[index] = parents[parents[index]];
            index = parents[index];
        }

        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Union(int[] parents, int[] sizes, int a, int b)
    {
        a = FindRoot(parents, a);
        b = FindRoot(parents, b);
        if (a == b)
        {
            return;
        }

        if (sizes[a] < sizes[b])
        {
            (a, b) = (b, a);
        }

        parents[b] = a;
        sizes[a] += sizes[b];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetHash(Vector256<double> point, Vector256<double> scale, int tableSize)
    {
        var scaled = Vector256.Floor(point * scale);
        long hash = ((long)scaled[0] * 73856093)
            ^ ((long)scaled[1] * 19349663)
            ^ ((long)scaled[2] * 83492791);

        long mod = hash % tableSize;
        if (mod < 0)
        {
            mod += tableSize;
        }

        return (int)mod;
    }

    private static void AddToGrid(
        int pointIndex,
        Vector256<double> point,
        Vector256<double> scale,
        int[] heads,
        int[] next,
        int tableSize)
    {
        int hash = GetHash(point, scale, tableSize);
        next[pointIndex] = heads[hash];
        heads[hash] = pointIndex;
    }

    private static void FindInGrid(
        ReadOnlySpan<Vector256<double>> points,
        int pointIndex,
        Vector256<double> point,
        double thresholdSq,
        Vector256<double> scale,
        int[] parents,
        int[] sizes,
        int[] heads,
        int[] next,
        int[] seen,
        int stamp,
        int tableSize)
    {
        var baseScaled = Vector256.Floor(point * scale);
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    var neighborPos = baseScaled + Vector256.Create((double)dx, dy, dz, 0.0);
                    int hash = GetHash(neighborPos, Vector256<double>.One, tableSize);
                    int current = heads[hash];
                    while (current != -1)
                    {
                        if (seen[current] != stamp)
                        {
                            seen[current] = stamp;
                            var diff = point - points[current];
                            if (Vector256.Dot(diff, diff) <= thresholdSq)
                            {
                                Union(parents, sizes, pointIndex, current);
                            }
                        }

                        current = next[current];
                    }
                }
    }

    public static bool EqualsApprox(this Vector256<double> a, Vector256<double> b, in double thresholdSquared)
    {
        var diff = a - b;
        double lengthSq = Vector256.Dot(diff, diff);
        return lengthSq <= thresholdSquared;
    }

    public static bool EqualsApprox(this Vector128<double> a, Vector128<double> b, in double thresholdSquared)
    {
        var diff = a - b;
        double lengthSq = Vector128.Dot(diff, diff);
        return lengthSq <= thresholdSquared;
    }

    public static bool IsCollinear(this Vector256<double> p, in Precision precision, Vector256<double> a, Vector256<double> b, out int position)
    {
        var ab = b - a;
        var ap = p - a;

        double abSq = Vector256.Dot(ab, ab);
        if (abSq <= precision.PointThresholdSquared)
        {
            position = 0;
            return Vector256.Dot(ap, ap) <= precision.PointThresholdSquared;
        }

        var cross = ap.CrossProduct(ab);
        double crossSq = Vector256.Dot(cross, cross);
        if (crossSq > precision.PointThresholdSquared * abSq)
        {
            position = 0;
            return false;
        }

        double dot = Vector256.Dot(ap, ab);
        position = dot < 0.0 ? -1 : dot > abSq ? 1 : 0;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCollinearBetween(this Vector256<double> p, in Precision precision, Vector256<double> a, Vector256<double> b)
    {
        var ab = b - a;
        var ap = p - a;
        var bp = p - b;

        double abSq = Vector256.Dot(ab, ab);
        if (abSq <= precision.PointThresholdSquared
            || Vector256.Dot(ap, ap) <= precision.PointThresholdSquared
            || Vector256.Dot(bp, bp) <= precision.PointThresholdSquared)
        {
            return false;
        }

        var cross = ap.CrossProduct(ab);
        double crossSq = Vector256.Dot(cross, cross);
        if (crossSq > precision.PointThresholdSquared * abSq)
        {
            return false;
        }

        double dot = Vector256.Dot(ap, ab);
        return dot > 0d && dot < abSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool IsCollinearExtendedSq(
        this Vector256<double> p,
        in Precision precision,
        Vector256<double> a,
        Vector256<double> b,
        double abSq,
        out double apSq,
        out bool swapped)
    {
        var ab = b - a;
        var ap = p - a;
        if (Vector256.Dot(ab, ap) < 0)
        {
            apSq = double.NaN;
            swapped = false;
            return false;
        }

        apSq = Vector256.Dot(ap, ap);
        swapped = abSq <= apSq;
        double baseLengthSq = swapped ? apSq : abSq;

        if (baseLengthSq <= precision.PointThresholdSquared)
        {
            return false;
        }

        var cross = ap.CrossProduct(ab);
        double crossSq = Vector256.Dot(cross, cross);

        return crossSq <= precision.PointThresholdSquared * baseLengthSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCollinear(this Vector128<double> p, in Precision precision, Vector128<double> a, Vector128<double> b, out int position)
    {
        var ab = b - a;
        var ap = p - a;

        double abSq = Vector128.Dot(ab, ab);
        if (abSq <= precision.PointThresholdSquared)
        {
            position = 0;
            return Vector128.Dot(ap, ap) <= precision.PointThresholdSquared;
        }

        double cross = ap.Area2(ab);
        double crossSq = cross * cross;
        if (crossSq > precision.PointThresholdSquared * abSq)
        {
            position = 0;
            return false;
        }

        double dot = Vector128.Dot(ap, ab);
        position = dot < 0.0 ? -1 : dot > abSq ? 1 : 0;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCollinearBetween(this Vector128<double> p, in Precision precision, Vector128<double> a, Vector128<double> b)
    {
        var ab = b - a;
        var ap = p - a;

        double abSq = Vector128.Dot(ab, ab);
        if (abSq <= precision.PointThresholdSquared)
        {
            return false;
        }

        double cross = ap.Area2(ab);
        double crossSq = cross * cross;
        if (crossSq > precision.PointThresholdSquared * abSq)
        {
            return false;
        }

        double dot = Vector128.Dot(ap, ab);
        return dot > 0.0 && dot < abSq;
    }
}
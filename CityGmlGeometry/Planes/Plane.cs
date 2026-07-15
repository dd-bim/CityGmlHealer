using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Planes;

/// <summary>
/// Einheitliche, unveränderliche Ebenendarstellung. <see cref="Kind"/> wählt nur dort einen
/// spezialisierten Rechenweg, wo die geometrische Einschränkung tatsächlich Arbeit spart.
/// Alle Koordinaten beziehen sich auf den unveränderlichen Anchor des BuildingParts.
/// </summary>
public readonly struct Plane
{
    private readonly ulong[]? _fitPointIndices;
    private readonly ulong[]? _sourcePointIndices;
    private readonly ulong[]? _fitOutliers;

    public readonly Vector256<double> Normal;
    public readonly double D;
    public readonly Vector256<double> Origin;
    public readonly Vector256<double> AxisX;
    public readonly Vector256<double> AxisY;
    public readonly PlaneKind Kind;

    /// <summary>Indizes in dem unveränderlichen <c>BuildingPart.Points</c>-Array.</summary>
    public ReadOnlySpan<ulong> SourcePointIndices => _sourcePointIndices;

    internal ReadOnlySpan<ulong> FitPointIndices => _fitPointIndices;
    internal ReadOnlySpan<ulong> FitOutliers => _fitOutliers;

    private Plane(Vector256<double> normal, double d, Vector256<double> axisX, PlaneKind kind,
        ulong[] fitPointIndices, ulong[] sourcePointIndices, ulong[] fitOutliers)
    {
        Normal = normal;
        D = d;
        Origin = normal * d; // Projektion von (0,0,0) auf die normierte Ebene.
        AxisX = axisX;
        AxisY = normal.CrossProduct(axisX);
        Kind = kind;
        _fitPointIndices = fitPointIndices;
        _sourcePointIndices = sourcePointIndices;
        _fitOutliers = fitOutliers;
    }

    internal static Plane Create(Vector256<double> normal, double d, Vector256<double> axisX,
        PlaneKind kind, BitSet fitPointIndices, BitSet sourcePointIndices, BitSet fitOutliers)
        => new(normal, d, axisX, kind, CopyExact(fitPointIndices.Chunks),
            CopyExact(sourcePointIndices.Chunks), CopyExact(fitOutliers.Chunks));

    private static ulong[] CopyExact(ReadOnlySpan<ulong> source)
    {
        int length = source.Length;
        while (length > 0 && source[length - 1] == 0) length--;
        return source[..length].ToArray();
    }

    private Plane WithOrientation(Vector256<double> normal, Vector256<double> axisX)
        => new(normal, -D, axisX, Kind, _fitPointIndices ?? [], _sourcePointIndices ?? [], _fitOutliers ?? []);

    public Plane Flipped() => Kind switch
    {
        PlaneKind.Horizontal => this,
        PlaneKind.Vertical => WithOrientation(-Normal, -AxisX),
        _ => WithOrientation(-Normal, AxisX),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DistanceToPoint(in Vector256<double> point) => Vector256.Dot(Normal, point) - D;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double DiHedralAngleCosTo(in Plane other) => Math.Abs(Vector256.Dot(Normal, other.Normal));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double NormalDot(in Plane other) => Vector256.Dot(Normal, other.Normal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToPlane(in Vector256<double> point, out double differenceSquared)
    {
        double distance = DistanceToPoint(point);
        differenceSquared = distance * distance;
        return Kind switch
        {
            PlaneKind.Horizontal => point.WithElement(2, -D),
            PlaneKind.Vertical => Vector256.Create(
                point[0] - (Normal[0] * distance), point[1] - (Normal[1] * distance), point[2], 0.0),
            _ => Vector256.FusedMultiplyAdd(Normal, Vector256.Create(-distance), point),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> ProjectToLocal(in Vector256<double> point)
        => Kind switch
        {
            PlaneKind.Horizontal => Vector128.Create(point[0], -point[1]),
            PlaneKind.Vertical => Vector128.Create(
                double.FusedMultiplyAdd(point[0] - Origin[0], AxisX[0],
                    (point[1] - Origin[1]) * AxisX[1]), point[2]),
            _ => ProjectGeneralToLocal(point),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<double> ProjectGeneralToLocal(in Vector256<double> point)
    {
        var delta = point - Origin;
        return Vector128.Create(Vector256.Dot(delta, AxisX), Vector256.Dot(delta, AxisY));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToGlobal(in Vector128<double> point)
        => Kind switch
        {
            PlaneKind.Horizontal => Vector256.Create(point[0], -point[1], -D, 0.0),
            PlaneKind.Vertical => Vector256.Create(
                double.FusedMultiplyAdd(point[0], AxisX[0], Origin[0]),
                double.FusedMultiplyAdd(point[0], AxisX[1], Origin[1]), point[1], 0.0),
            _ => Vector256.FusedMultiplyAdd(Vector256.Create(point[1]), AxisY,
                Vector256.FusedMultiplyAdd(Vector256.Create(point[0]), AxisX, Origin)),
        };

    public static bool TryIntersectThree(in Plane p1, in Plane p2, in Plane p3, out Vector256<double> point)
    {
        var c23 = VectorExtensions.CrossProduct(p2.Normal, p3.Normal);
        double det = Vector256.Dot(p1.Normal, c23);
        if (Math.Abs(det) < 1e-12) { point = default; return false; }
        var c31 = VectorExtensions.CrossProduct(p3.Normal, p1.Normal);
        var c12 = VectorExtensions.CrossProduct(p1.Normal, p2.Normal);
        double invDet = 1.0 / det;
        point = Vector256.FusedMultiplyAdd(c23, Vector256.Create(p1.D * invDet),
            Vector256.FusedMultiplyAdd(c31, Vector256.Create(p2.D * invDet), c12 * (p3.D * invDet)));
        return true;
    }

    public static bool TryIntersectTwo(in Plane p1, in Plane p2, in Vector256<double> near, out Vector256<double> point)
    {
        var direction = VectorExtensions.CrossProduct(p1.Normal, p2.Normal);
        double lengthSquared = Vector256.Dot(direction, direction);
        if (lengthSquared < 1e-12) { point = default; return false; }
        double inverse = 1.0 / lengthSquared;
        var anchor = Vector256.FusedMultiplyAdd(VectorExtensions.CrossProduct(p2.Normal, direction),
            Vector256.Create(p1.D * inverse), VectorExtensions.CrossProduct(direction, p1.Normal) * (p2.D * inverse));
        double t = Vector256.Dot(direction, near - anchor) * inverse;
        point = Vector256.FusedMultiplyAdd(direction, Vector256.Create(t), anchor);
        return true;
    }
}

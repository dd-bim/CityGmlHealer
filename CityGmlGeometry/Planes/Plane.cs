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

    /// <summary>
    /// Wurde der Punkt mit diesem Index beim Ebenen-Fit als Ausreißer verworfen? Die Ausreißer
    /// liegen als gepackte Bitmaske vor; der Index ist ein Punktindex, kein Chunk-Index.
    /// </summary>
    internal bool IsFitOutlier(int pointIndex)
    {
        var outliers = FitOutliers;   // null wird hier zur leeren Span
        int chunk = pointIndex >> 6;
        return pointIndex >= 0 && chunk < outliers.Length
            && (outliers[chunk] & (1UL << (pointIndex & 63))) != 0;
    }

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
    public double NormalDot(in Plane other) => Vector256.Dot(Normal, other.Normal);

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
}

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Planes;

/// <summary>
/// EINE Ebenen-Darstellung für alle drei fachlichen Ebenenarten (<see cref="PlaneKind"/>), als
/// unveränderlicher Wert-Typ statt einer Interface+3-Klassen-Hierarchie. Der Grund: bei getrennten
/// Implementierungen musste die Invariante <c>AxisY = Normal × AxisX</c> in jeder Klasse einzeln
/// hergestellt werden -- genau daraus entstand in der Vorgänger-Codebasis ein Vorzeichenfehler
/// (<c>VerticalPlane.From3Points</c> nutzte versehentlich die entgegengesetzte Konvention zum
/// N-Punkte-Pfad derselben Klasse). Hier gibt es nur einen einzigen Konstruktor, der die Achse
/// erzwingt -- ein zweiter, abweichender Code-Pfad ist strukturell unmöglich.
/// </summary>
public readonly struct Plane : IDisposable
{
    private readonly ulong[]? _pointIndicesArr, _outliersArr;
    private readonly ReadOnlyMemory<ulong> _pointIndices, _outliers;


    public readonly Vector256<double> Normal;
    public readonly double D;

    /// <summary>2D-Projektionsursprung. Liegt per Konstruktion auf der Ebene (<c>Dot(Origin, Normal) == D</c>).</summary>
    public readonly Vector256<double> Origin;

    public readonly Vector256<double> AxisX;

    /// <summary>Immer <c>Normal × AxisX</c> -- nie unabhängig gesetzt, siehe Typ-Dokumentation.</summary>
    public readonly Vector256<double> AxisY;

    public readonly PlaneKind Kind;

    public ReadOnlySpan<ulong> PointIndices => _pointIndices.Span;

    public ReadOnlySpan<ulong> Outliers => _outliers.Span;

    private Plane(Vector256<double> normal,
        Vector256<double> origin,
        Vector256<double> axisX,
        PlaneKind kind,
        ReadOnlySpan<ulong> pointIndices,
        ReadOnlySpan<ulong> outliers)
    {
        Normal = normal;
        Origin = origin;
        D = Vector256.Dot(normal, origin);
        AxisX = axisX;
        AxisY = normal.CrossProduct(axisX);
        Kind = kind;
        _pointIndicesArr = ArrayPool<ulong>.Shared.Rent(pointIndices.Length);
        _outliersArr = ArrayPool<ulong>.Shared.Rent(outliers.Length);
        pointIndices.CopyTo(_pointIndicesArr);
        outliers.CopyTo(_outliersArr);
        _pointIndices = new ReadOnlyMemory<ulong>(_pointIndicesArr, 0, _pointIndicesArr.Length);
        _outliers = new ReadOnlyMemory<ulong>(_outliersArr, 0, _outliersArr.Length);
    }

    public void Dispose()
    {
        if (_pointIndicesArr != null)
        {
            ArrayPool<ulong>.Shared.Return(_pointIndicesArr);
        }
        if (_outliersArr != null)
        {
            ArrayPool<ulong>.Shared.Return(_outliersArr);
        }
    }

    /// <summary>Nur für <see cref="PlaneFit"/> gedacht -- Aufrufer trägt die Verantwortung, dass <paramref name="normal"/>/<paramref name="axisX"/> normiert und orthogonal sind.</summary>
    internal static Plane Create(Vector256<double> normal, Vector256<double> origin, Vector256<double> axisX, PlaneKind kind,
        BitSet pointIndices,
        BitSet outliers)
        => new(normal, origin, axisX, kind, pointIndices.Chunks, outliers.Chunks);

    /// <summary>
    /// Gespiegelte Ebene (Normale zeigt in die Gegenrichtung). Horizontal-Flächen (Ground) werden
    /// per Definition NIE gespiegelt -- eine Ground-Fläche zeigt immer nach unten/außen, ein Flip
    /// wäre ein Orientierungsfehler auf einer höheren Ebene, kein legitimer Zustand dieser Fläche.
    /// </summary>
    public Plane Flipped() => Kind switch
    {
        PlaneKind.Horizontal => this,
        // AxisX wird mitgespiegelt, damit AxisY (bei Vertical konstruktionsbedingt Welt-Z) UNVERÄNDERT bleibt.
        PlaneKind.Vertical => new(-Normal, Origin, -AxisX, Kind, PointIndices, Outliers),
        // AxisX bleibt, AxisY kehrt sich automatisch mit Normal um (Cross-Produkt-Linearität).
        _ => new(-Normal, Origin, AxisX, Kind, PointIndices, Outliers),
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
        double dist = DistanceToPoint(point);
        differenceSquared = dist * dist;
        return Vector256.FusedMultiplyAdd(Normal, Vector256.Create(-dist), point);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<double> ProjectToLocal(in Vector256<double> point3d)
    {
        var d = point3d - Origin;
        double px = Vector256.Dot(d, AxisX);
        double py = Vector256.Dot(d, AxisY);
        return Vector128.Create(px, py);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<double> ProjectToGlobal(in Vector128<double> point2d)
    {
        var px = Vector256.Create(point2d[0]);
        var py = Vector256.Create(point2d[1]);
        return Vector256.FusedMultiplyAdd(py, AxisY, Vector256.FusedMultiplyAdd(px, AxisX, Origin));
    }

    /// <summary>
    /// Schnittpunkt dreier Ebenen über Cramersche Regel, EINE Formel für alle 27 Kind-Kombinationen
    /// (ersetzt die alte, nach Ebenenart aufgefächerte <c>IntersectPlanes</c>-Überladungsfamilie --
    /// mit einer einheitlichen <see cref="Normal"/>/<see cref="D"/>-Repräsentation braucht die lineare
    /// Algebra keine Typkenntnis mehr). <c>false</c> bei (nahezu) parallelen/singulären Ebenen.
    /// </summary>
    public static bool TryIntersectThree(in Plane p1, in Plane p2, in Plane p3, out Vector256<double> point)
    {
        var c23 = VectorExtensions.CrossProduct(p2.Normal, p3.Normal);
        double det = Vector256.Dot(p1.Normal, c23);
        if (Math.Abs(det) < 1e-12)
        {
            point = default;
            return false;
        }

        var c31 = VectorExtensions.CrossProduct(p3.Normal, p1.Normal);
        var c12 = VectorExtensions.CrossProduct(p1.Normal, p2.Normal);
        double invDet = 1.0 / det;

        point = Vector256.FusedMultiplyAdd(c23, Vector256.Create(p1.D * invDet),
                Vector256.FusedMultiplyAdd(c31, Vector256.Create(p2.D * invDet), c12 * (p3.D * invDet)));
        return true;
    }

    /// <summary>
    /// Nächster Punkt zur Schnittgeraden zweier Ebenen, ausgehend von <paramref name="near"/>
    /// (Minimalabstands-Projektion). Gleiche Vereinheitlichung wie <see cref="TryIntersectThree"/>.
    /// </summary>
    public static bool TryIntersectTwo(in Plane p1, in Plane p2, in Vector256<double> near, out Vector256<double> point)
    {
        var dir = VectorExtensions.CrossProduct(p1.Normal, p2.Normal);
        double dirLenSq = Vector256.Dot(dir, dir);
        if (dirLenSq < 1e-12)
        {
            point = default;
            return false;
        }

        double invDirLenSq = 1.0 / dirLenSq;
        var n2xd = VectorExtensions.CrossProduct(p2.Normal, dir);
        var dxn1 = VectorExtensions.CrossProduct(dir, p1.Normal);
        var anchor = Vector256.FusedMultiplyAdd(n2xd, Vector256.Create(p1.D * invDirLenSq), dxn1 * (p2.D * invDirLenSq));

        double t = Vector256.Dot(dir, near - anchor) * invDirLenSq;
        point = Vector256.FusedMultiplyAdd(dir, Vector256.Create(t), anchor);
        return true;
    }
}

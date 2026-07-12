using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

/// <summary>
/// Holds numeric tolerances and formatting rules used throughout geometry processing.
/// </summary>
public readonly struct Precision
{
    public readonly int Decimals;

    public readonly double DecimalsThreshold;

    public readonly double DecimalsThresholdSquared;

    private readonly string _format;

    public readonly double PointThreshold;

    public readonly double PlaneThreshold;

    public readonly double PointThresholdSquared;

    public readonly double PlaneThresholdSquared;

    public Precision(int decimals, double pointThreshold, double planeThreshold)
    {
        Decimals = Math.Clamp(decimals, 0, 9);
        PointThreshold = pointThreshold;
        PlaneThreshold = planeThreshold;

        double ds = double.Exp10(Decimals);
        DecimalsThreshold = 1.0 / ds;
        DecimalsThresholdSquared = DecimalsThreshold * DecimalsThreshold;

        PointThresholdSquared = pointThreshold * pointThreshold;
        PlaneThresholdSquared = planeThreshold * planeThreshold;
        _format = Decimals > 0 ? "0." + new string('#', Decimals) : "0";
    }

    /// <summary>
    /// Formats a 3D vector according to the configured decimal precision.
    /// </summary>
    public string FormatXYZ(Vector256<double> vector)
    {
        Span<char> buf = stackalloc char[96];
        var handler = new DefaultInterpolatedStringHandler(2, 3, CultureInfo.InvariantCulture, buf);
        handler.AppendFormatted(vector[0], _format);
        handler.AppendLiteral(" ");
        handler.AppendFormatted(vector[1], _format);
        handler.AppendLiteral(" ");
        handler.AppendFormatted(vector[2], _format);
        return handler.ToStringAndClear();
    }

}
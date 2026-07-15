using System.Globalization;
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

    /// <summary>Maximaler Outlier-Anteil je unabhängigem Plane-Fit beziehungsweise Teil-Surface.</summary>
    public readonly double MaxPlaneOutlierRatio;

    public Precision(int decimals, double pointThreshold, double planeThreshold,
        double maxPlaneOutlierRatio = 1.0 / 3.0)
    {
        Decimals = Math.Clamp(decimals, 0, 9);
        PointThreshold = pointThreshold;
        PlaneThreshold = planeThreshold;
        MaxPlaneOutlierRatio = double.IsFinite(maxPlaneOutlierRatio)
            ? Math.Clamp(maxPlaneOutlierRatio, 0.0, 0.95)
            : 1.0 / 3.0;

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
        Span<char> buf = stackalloc char[384];
        if (!TryFormatXYZ(vector, buf, out int charsWritten))
            throw new InvalidOperationException("The XYZ coordinate exceeds the formatting buffer.");
        return new string(buf[..charsWritten]);
    }

    /// <summary>Formatiert XYZ ohne Zwischenstring direkt in den Zielpuffer.</summary>
    public bool TryFormatXYZ(Vector256<double> vector, Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;
        for (int coordinate = 0; coordinate < 3; coordinate++)
        {
            if (coordinate != 0)
            {
                if ((uint)charsWritten >= (uint)destination.Length) return false;
                destination[charsWritten++] = ' ';
            }
            if (!vector[coordinate].TryFormat(destination[charsWritten..], out int written,
                _format, CultureInfo.InvariantCulture))
                return false;
            charsWritten += written;
        }
        return true;
    }

}

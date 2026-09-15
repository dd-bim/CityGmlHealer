using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry.Planes;

/// <summary>
/// Zyklischer Jacobi-Eigenwertlöser für symmetrische 3x3-Kovarianzmatrizen (Ebenen-Fitting).
/// Eigenständiger Helfer statt Teil einer Ebenenklasse, damit er unabhängig von <see cref="PlaneFit"/>
/// getestet/wiederverwendet werden kann.
/// </summary>
internal static class JacobiEigen
{
    /// <summary>
    /// Liefert den Eigenvektor zum kleinsten Eigenwert sowie alle drei Eigenwerte 
    /// sortiert von groß (Länge) nach klein (Dicke).
    /// </summary>
    public static (Vector256<double> Normal, double L1, double L2, double L3) SolveMin(
        double d1, double d2, double d3, double off12, double off13, double off23)
    {
        var v1 = Vector256.Create(1.0, 0.0, 0.0, 0.0);
        var v2 = Vector256.Create(0.0, 1.0, 0.0, 0.0);
        var v3 = Vector256.Create(0.0, 0.0, 1.0, 0.0);

        for (int i = 0; i < 8; i++)
        {
            if (Math.Abs(off12) + Math.Abs(off13) + Math.Abs(off23) < 1e-25)
                break;
            Rotate(ref d1, ref d2, ref off12, ref off13, ref off23, ref v1, ref v2);
            Rotate(ref d1, ref d3, ref off13, ref off12, ref off23, ref v1, ref v3);
            Rotate(ref d2, ref d3, ref off23, ref off12, ref off13, ref v2, ref v3);
        }

        // Sortierung der Eigenwerte bestimmen (L1 >= L2 >= L3)
        double l1, l2, l3;
        Vector256<double> normal;

        if (d1 <= d2 && d1 <= d3)
        {
            normal = v1; l3 = d1;
            if (d2 >= d3) { l1 = d2; l2 = d3; } else { l1 = d3; l2 = d2; }
        }
        else if (d2 <= d1 && d2 <= d3)
        {
            normal = v2; l3 = d2;
            if (d1 >= d3) { l1 = d1; l2 = d3; } else { l1 = d3; l2 = d1; }
        }
        else
        {
            normal = v3; l3 = d3;
            if (d1 >= d2) { l1 = d1; l2 = d2; } else { l1 = d2; l2 = d1; }
        }

        return (normal, l1, l2, l3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rotate(
        ref double d1, ref double d2, ref double off, ref double a, ref double b,
        ref Vector256<double> v1, ref Vector256<double> v2)
    {
        if (Math.Abs(off) < 1e-25)
            return;
        double h = d2 - d1;
        double t = Math.Abs(off) < Math.Abs(h) * 1e-16
            ? off / h
            : (0.5 * h / off < 0 ? -1.0 : 1.0) / (Math.Abs(0.5 * h / off) + double.Hypot(1.0, 0.5 * h / off));
        double c = 1.0 / double.Hypot(1.0, t);
        double s = t * c;
        double tau = s / (1.0 + c);
        d1 = double.FusedMultiplyAdd(-t, off, d1);
        d2 = double.FusedMultiplyAdd(t, off, d2);
        off = 0.0;
        double aOld = a;
        a = double.FusedMultiplyAdd(double.FusedMultiplyAdd(a, tau, b), -s, a);
        b = double.FusedMultiplyAdd(double.FusedMultiplyAdd(-b, tau, aOld), s, b);
        var vc = Vector256.Create(c);
        var vs = Vector256.Create(s);
        var v1Old = v1;
        v1 = Vector256.FusedMultiplyAdd(Vector256.Negate(vs), v2, v1 * vc);
        v2 = Vector256.FusedMultiplyAdd(vs, v1Old, v2 * vc);
    }
}

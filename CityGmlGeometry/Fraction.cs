using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

// <summary>
/// Represents an immutable fraction in the closed interval [0,1] with 64-bit precision.
/// </summary>
/// <remarks>
/// <para>This struct provides exact rational arithmetic for positions along edges/segments.</para>
/// <para><b>Invariants:</b></para>
/// <list type="bullet">
/// <item>Num ∈ [0, Den]</item>
/// <item>Den > 0 (except for NaN where Den = 0)</item>
/// <item>Fractions are GCD-normalized when created via <see cref="Create"/></item>
/// </list>
/// <para>Comparison uses the Stern-Brocot algorithm to avoid multiplication overflow.</para>
/// </remarks>
/// <param name="Num">The numerator of the fraction.</param>
/// <param name="Den">The denominator of the fraction.</param>
public readonly record struct Fraction
    : IComparable<Fraction>,
      IEquatable<Fraction>
{
    /// <summary>Maximum value that can be safely multiplied by 10 without overflow.</summary>
    public static readonly ulong MaxMul10 = ulong.MaxValue / 10UL;

    public const ulong MaxDouble = 1UL << 53;

    private static readonly Fraction zero = new(0UL, 1UL);
    /// <summary>The fraction representing zero (0/1).</summary>
    public static ref readonly Fraction Zero => ref zero;

    private static readonly Fraction one = new(1UL, 1UL);
    /// <summary>The fraction representing one (1/1).</summary>
    public static ref readonly Fraction One => ref one;

    private static readonly Fraction nan = new(0UL, 0UL);
    /// <summary>A special "Not a Number" fraction (0/0) used for invalid states.</summary>
    public static ref readonly Fraction NaN => ref nan;

    /// <summary>Gets whether this fraction is NaN (denominator is zero).</summary>
    public bool IsNaN => Den == 0UL;

    /// <summary>Gets whether this fraction equals zero.</summary>
    public bool IsZero => Num == 0UL;

    /// <summary>Gets whether this fraction equals one.</summary>
    public bool IsOne => Num == Den;

    /// <summary>Gets whether this fraction is a valid number strictly between 0 and 1.</summary>
    public bool IsNumber => Num != Den && Den != 0UL;


    public readonly ulong Num, Den;

    private Fraction(ulong num, ulong den)
    {
        Num = num;
        Den = den;
    }
    private Fraction(ulong num, ulong den, bool normalize, ulong div)
    {
        if (normalize)
        {
            num /= div;
            den /= div;
        }
        Num = num;
        Den = den;
    }

    /// <summary>
    /// Creates a normalized fraction in the closed interval [0,1].
    /// </summary>
    /// <param name="numerator">The numerator (must be in [0, denominator]).</param>
    /// <param name="denominator">The denominator (must be positive).</param>
    /// <param name="fraction">When successful, contains the normalized fraction.</param>
    /// <returns><see langword="true"/> if the fraction was created successfully; otherwise <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool Create(long numerator, long denominator, out Fraction fraction)
    {
        if (denominator < 0L)
        {
            numerator = -numerator;
            denominator = -denominator;
        }

        if (denominator == 0L || numerator < 0L || numerator > denominator)
        {
            fraction = NaN;
            return false;
        }

        ulong unum = (ulong)numerator;
        ulong uden = (ulong)denominator;

        fraction = numerator == 0 ? Zero
            : numerator == denominator ? One
            : new Fraction(unum, uden, Gcd(unum, uden, out ulong div), div);
        return true;
    }

    /// <summary>
    /// Computes the GCD of two numbers using the Euclidean algorithm.
    /// </summary>
    /// <returns><see langword="true"/> if GCD is greater than 1 (reduction possible).</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool Gcd(ulong a, ulong b, out ulong div)
    {
        if (a == 0)
        {
            div = b;
        }
        else if (b == 0)
        {
            div = a;
        }
        else
        {
            int shift = BitOperations.TrailingZeroCount(a | b);
            a >>= BitOperations.TrailingZeroCount(a);

            do
            {
                b >>= BitOperations.TrailingZeroCount(b);
                if (a > b) (a, b) = (b, a);
                b -= a;
            } while (b != 0);

            div = a << shift;
        }
        return div > 1;
    }

    /// <summary>
    /// Computes the GCD of two numbers using the Euclidean algorithm.
    /// </summary>
    /// <returns><see langword="true"/> if GCD is greater than 1 (reduction possible).</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool Gcd(UInt128 a, UInt128 b, out UInt128 div)
    {
        if (a == 0)
        {
            div = b;
        }
        else if (b == 0)
        {
            div = a;
        }
        else
        {
            int shift = (int)UInt128.TrailingZeroCount(a | b);
            a >>= (int)UInt128.TrailingZeroCount(a);

            do
            {
                b >>= (int)UInt128.TrailingZeroCount(b);
                if (a > b) (a, b) = (b, a);
                b -= a;
            } while (b != 0);

            div = a << shift;
        }
        return div > 1;
    }

    /// <summary>
    /// Returns the complement of this fraction (1 - this).
    /// </summary>
    /// <returns>A fraction representing (Den - Num) / Den.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public Fraction Reverse()
        => Num == 0UL ? One : Num == Den ? Zero : new Fraction(Den - Num, Den);

    /// <summary>
    /// Compares two fractions using the Stern-Brocot algorithm without multiplication.
    /// </summary>
    /// <remarks>
    /// <para>Avoids overflow by stepwise comparison of continued fraction expansions.</para>
    /// <para>Uses the property that two fractions a/b and c/d have the same continued fraction
    /// expansion if and only if a/b = c/d. The algorithm compares quotients during
    /// continued division (Euclidean algorithm) and inverts the comparison result at each step.</para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int Compare(Fraction a, Fraction b)
    {
        // Cross-multiply using Int128 to prevent overflow
        // a.Num / a.Den <=> b.Num / b.Den  => a.Num * b.Den <=> b.Num * a.Den
        UInt128 left = ulong.BigMul(a.Num, b.Den);
        UInt128 right = ulong.BigMul(b.Num, a.Den);

        return left.CompareTo(right);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool Equals(Fraction other) => (Num == other.Num && Den == other.Den)   // sehr schneller Pfad für normalisierte/identische Darstellungen
       || Compare(this, other) == 0;

    public override int GetHashCode() => HashCode.Combine(Num, Den);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public int CompareTo(Fraction other)
    {
        return Den == other.Den ? Num.CompareTo(other.Num)
            : Num == other.Num ? other.Den.CompareTo(Den)
            : IsZero ? other.IsZero ? 0 : -1
            : IsOne ? other.IsOne ? 0 : 1
            : other.IsZero ? 1 : other.IsOne ? -1
            : Compare(this, other);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool TrySubtract(in Fraction a, in Fraction b, out Fraction result, out bool isNegative)
    {
        if (a.IsNaN || b.IsNaN)
        {
            result = NaN;
            isNegative = false;
            return false;
        }

        UInt128 left = ulong.BigMul(a.Num, b.Den);
        UInt128 right = ulong.BigMul(b.Num, a.Den);

        if (left == right)
        {
            result = Zero;
            isNegative = false;
            return true;
        }

        isNegative = left < right;
        UInt128 diffNum = isNegative ? right - left : left - right;
        UInt128 diffDen = ulong.BigMul(a.Den, b.Den);

        if (Gcd(diffNum, diffDen, out UInt128 div))
        {
            diffNum /= div;
            diffDen /= div;
        }

        if (diffNum > ulong.MaxValue || diffDen > ulong.MaxValue)
        {
            result = NaN;
            return false;
        }

        ulong num = (ulong)diffNum;
        ulong den = (ulong)diffDen;
        result = num == 0UL ? Zero
            : num == den ? One
            : new Fraction(num, den);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool TrySubtract(in Fraction other, out Fraction result, out bool isNegative)
        => TrySubtract(this, other, out result, out isNegative);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static double RatioToDoubleRounded(UInt128 num, UInt128 den)
    {
        // 1. Basisfälle
        if (den == UInt128.Zero) return double.NaN;
        if (num == UInt128.Zero) return 0.0;

        // 2. Bit-Längen bestimmen (Intrinsics)
        int la = 128 - (int)UInt128.LeadingZeroCount(num);
        int lb = 128 - (int)UInt128.LeadingZeroCount(den);

        // Ziel: 53-Bit Mantisse (Bereich [2^52, 2^53))
        int k = 52 + lb - la;

        Debug.Assert(!(k > 120 || k < -120), "k is out of expected range");

        (UInt128 q, UInt128 rem) = k >= 0
            ? UInt128.DivRem(num << k, den)
            : UInt128.DivRem(num, den << -k);

        // Normalisierung (meist 0-1 Durchlauf)
        while (q < ((UInt128)1 << 52))
        {
            k++;
            (q, rem) = k >= 0
                ? UInt128.DivRem(num << k, den)
                : UInt128.DivRem(num, den << -k);
        }

        // 3. Round to nearest, ties to even
        UInt128 currentDen = (k >= 0) ? den : (den << -k);
        UInt128 half = currentDen >> 1;

        // Wenn der Rest größer als die Hälfte ist ODER 
        // wenn der Rest exakt die Hälfte ist UND die letzte Stelle von q ungerade ist:
        if (rem > half || (rem == half && half != 0 && !UInt128.IsEvenInteger(q)))
        {
            q++;
        }

        // Korrektur bei Überlauf der Mantisse durch Runden
        if (q >= (UInt128.One << 53))
        {
            q >>= 1;
            k--;
        }

        // 4. Double-Konstruktion
        int exponent = 52 - k;
        int biasedExponent = exponent + 1023;

        // Normaler Bereich: Manueller Bit-Zusammenbau für Performance
        if (biasedExponent >= 1 && biasedExponent <= 2046)
        {
            ulong mantissa = (ulong)(q & ((UInt128.One << 52) - 1));
            ulong bits = ((ulong)biasedExponent << 52) | mantissa;
            return BitConverter.UInt64BitsToDouble(bits);
        }

        // Grenzbereiche: ScaleB ist hier am sichersten und präzisesten
        // Deckt Subnormal (biasedExponent <= 0) und Infinity ab.
        return double.ScaleB((double)q, exponent - 52);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public Vector128<double> PointAtSIMD(Vector128<long> src, Vector128<long> tgt)
    {
        // 1. Basisfälle (Schnelle Exits direkt über Register-Eigenschaften)
        if (Den == 0UL) return Vector128.Create(double.NaN);
        if (Num == 0UL) return Vector128.ConvertToDouble(src); // Wandelt [x, y] direkt in double-Register um
        if (Num == Den) return Vector128.ConvertToDouble(tgt);

        // 2. Kanten-Richtungsvektor parallel im Register berechnen
        // dEdge = [tgt.X - src.X, tgt.Y - src.Y] -> [dx, dy]
        Vector128<long> dEdge = tgt - src;

        long srcX = src.GetElement(0);
        long srcY = src.GetElement(1);
        long dx = dEdge.GetElement(0);
        long dy = dEdge.GetElement(1);

        // 3. Hochpräzise Zählerberechnung via Int128
        // Formel: src * Den + dx * Num
        Int128 numX = ((Int128)srcX * (Int128)Den) + ((Int128)dx * (Int128)Num);
        Int128 numY = ((Int128)srcY * (Int128)Den) + ((Int128)dy * (Int128)Num);

        // 4. Vorzeichen isolieren und Absolutwerte für die Division bestimmen
        bool negX = numX < 0;
        bool negY = numY < 0;

        UInt128 absX = negX ? (UInt128)(-numX) : (UInt128)numX;
        UInt128 absY = negY ? (UInt128)(-numY) : (UInt128)numY;

        // 5. Exakte Fließkomma-Konvertierung (skalar, da UInt128-Division)
        double x = RatioToDoubleRounded(absX, (UInt128)Den);
        double y = RatioToDoubleRounded(absY, (UInt128)Den);

        // 6. Branchless Vorzeichen-Korrektur über Bit-XOR auf double-Ebene
        // Das Vorzeichen-Bit bei double ist das allererste Bit (0x8000000000000000UL)
        ulong signMaskX = negX ? 0x8000000000000000UL : 0UL;
        ulong signMaskY = negY ? 0x8000000000000000UL : 0UL;

        ulong xBits = BitConverter.DoubleToUInt64Bits(x) ^ signMaskX;
        ulong yBits = BitConverter.DoubleToUInt64Bits(y) ^ signMaskY;

        // Das fertige Ergebnis direkt als Vektor zusammenbauen und zurückgeben
        return Vector128.Create(
            BitConverter.UInt64BitsToDouble(xBits),
            BitConverter.UInt64BitsToDouble(yBits)
        );
    }

    // Operators

    /// <summary>Less than comparison operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool operator <(Fraction a, Fraction b) => a.CompareTo(b) < 0;

    /// <summary>Greater than comparison operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool operator >(Fraction a, Fraction b) => a.CompareTo(b) > 0;

    /// <summary>Less than or equal comparison operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool operator <=(Fraction a, Fraction b) => a.CompareTo(b) <= 0;

    /// <summary>Greater than or equal comparison operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool operator >=(Fraction a, Fraction b) => a.CompareTo(b) >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool ScaleTo(in Fraction other, out Fraction result)
    {
        if (other.Num == 0UL) { result = NaN; return false; }

        UInt128 scaledNum = ulong.BigMul(Num, other.Den);
        UInt128 scaledDen = ulong.BigMul(Den, other.Num);

        // Bereichsprüfung: Resultat muss im Intervall [0, 1] liegen
        if (scaledNum > scaledDen)
        {
            result = NaN;
            return false;
        }

        if (scaledNum == 0)
        {
            result = Zero;
            return true;
        }

        if (scaledNum == scaledDen)
        {
            result = One;
            return true;
        }

        // Kürzen
        if (Gcd(scaledNum, scaledDen, out UInt128 div))
        {
            scaledNum /= div;
            scaledDen /= div;
        }

        // Passt das Ergebnis zurück in Fraction (ulong)?
        if (scaledDen > ulong.MaxValue)
        {
            result = NaN;
            return false;
        }

        result = new Fraction((ulong)scaledNum, (ulong)scaledDen);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => $"{ToString(6)} ({Num}/{Den})";

    /// <summary>
    /// Converts the fraction to a decimal string with specified precision.
    /// </summary>
    /// <param name="precision">Number of decimal places.</param>
    /// <returns>A string representation of the fraction as a decimal.</returns>
    public string ToString(int precision)
    {
        if (IsNaN) return "NaN";

        // Wir reservieren genug Platz auf dem Stack (Präfix "0." + Precision + Puffer)
        Span<char> buffer = stackalloc char[precision + 8];

        return TryFormat(buffer, out int charsWritten, precision) ? new string(buffer[..charsWritten]) : "Error";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public bool TryFormat(Span<char> destination, out int charsWritten, int precision)
    {
        charsWritten = 0;
        if (IsNaN) return false;

        // Fast Paths für 0 und 1
        if (Num == 0UL) { if (destination.Length < 1) return false; destination[0] = '0'; charsWritten = 1; return true; }
        if (Num == Den) { if (destination.Length < 1) return false; destination[0] = '1'; charsWritten = 1; return true; }

        // "0." Präfix schreiben
        if (destination.Length < 2 + precision) return false;
        destination[0] = '0';
        destination[1] = '.';
        charsWritten = 2;

        if (Den <= MaxMul10)
        {
            // Schneller Pfad mit ulong
            ulong n = Num;
            for (int i = 0; i < precision; i++)
            {
                n *= 10;
                (ulong digit, n) = ulong.DivRem(n, Den);
                destination[charsWritten++] = (char)('0' + digit);
            }
        }
        else
        {
            // Sicherer Pfad mit UInt128
            UInt128 n = Num;
            UInt128 d = Den;
            for (int i = 0; i < precision; i++)
            {
                n *= 10;
                (UInt128 digit, n) = UInt128.DivRem(n, d);
                destination[charsWritten++] = (char)('0' + (long)digit);
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public double ToDouble()
    {
        return Den == 0UL ? double.NaN : Num == 0UL ? 0d
            : Num == Den ? 1d
            : Den <= MaxDouble ? (double)Num / (double)Den
            : RatioToDoubleRounded((UInt128)Num, (UInt128)Den);
    }
}

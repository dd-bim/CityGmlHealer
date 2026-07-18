using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlGeometry;

/// <summary>
/// SIMD-gestützte Hilfsmethoden für <see cref="Vector128{T}"/>- und <see cref="Vector256{T}"/>-Punkte.
/// Zwei Koordinatenwelten werden bedient: ganzzahlige 2D-Rasterpunkte (<see cref="Vector128{Int64}"/>),
/// wie sie die Index-Triangulation (<c>Triangulation</c>) für exakte Schnitt-/Orientierungstests verwendet,
/// sowie 3D-Gleitkommapunkte (<see cref="Vector256{Double}"/>) aus der Flächenverarbeitung in
/// der Healing-Pipeline.
/// </summary>
public static class VectorExtensions
{
    /// <summary>Shuffle-Maske, die die X- und Y-Komponente eines <see cref="Vector128{T}"/> vertauscht: (x,y) → (y,x).</summary>
    public static readonly Vector128<long> MaskYX = Vector128.Create(1L, 0L);

    /// <summary>Bitmaske mit gesetztem Vorzeichenbit nur in der X-Komponente, für ein XOR-basiertes Vorzeichenflip einer einzelnen Komponente.</summary>
    public static readonly Vector128<double> SignFlipX = Vector128.Create(0x8000000000000000L, 0L).AsDouble();

    /// <summary>Bitmaske mit gesetztem Vorzeichenbit nur in der Y-Komponente, für ein XOR-basiertes Vorzeichenflip einer einzelnen Komponente.</summary>
    public static readonly Vector128<double> SignFlipY = Vector128.Create(0L, 0x8000000000000000L).AsDouble();

    /// <summary>Shuffle-Maske (x,x,y,w), verwendet für das 3D-Kreuzprodukt.</summary>
    public static readonly Vector256<long> MaskXXYW = Vector256.Create(0L, 0L, 1L, 3L);

    /// <summary>Shuffle-Maske (y,z,z,w), Gegenstück zu <see cref="MaskXXYW"/>.</summary>
    public static readonly Vector256<long> MaskYZZW = Vector256.Create(1L, 2L, 2L, 3L);

    /// <summary>Shuffle-Maske (y,z,x,w) für die zyklische Vorwärtsrotation in <see cref="CrossProduct"/>.</summary>
    public static readonly Vector256<long> MaskYZXW = Vector256.Create(1L, 2L, 0L, 3L);

    /// <summary>Shuffle-Maske (z,x,y,w), Gegenstück zu <see cref="MaskYZXW"/> in <see cref="CrossProduct"/>.</summary>
    public static readonly Vector256<long> MaskZXYW = Vector256.Create(2L, 0L, 1L, 3L);

    /// <summary>Konstante Normale (0,0,-1,0) der horizontalen Bodenebene (nach unten zeigend).</summary>
    public static readonly Vector256<double> NegUnitZ = Vector256.Create(0, 0, -1.0, 0);

    /// <summary>Liefert die X-Komponente eines ganzzahligen Rasterpunkts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long X(this Vector128<long> v) => v.GetElement(0);

    /// <summary>Liefert die Y-Komponente eines ganzzahligen Rasterpunkts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Y(this Vector128<long> v) => v.GetElement(1);

    /// <summary>
    /// Wandelt einen globalen Gleitkomma-Punkt in einen ganzzahligen Rasterpunkt um:
    /// <c>round((globalPoint - min) * scaleToInteger)</c>.
    /// Solange <paramref name="min"/> und <paramref name="scaleToInteger"/> aus
    /// <c>Triangulation.TryDetermineGridScale</c> stammen, liegen die Ergebniskomponenten garantiert im
    /// Bereich <c>[0, Triangulation.MaxCoordinate]</c> (= <c>int.MaxValue - 1</c>). Diese Bereichsgarantie
    /// ist Voraussetzung für die Überlaufsicherheit der <c>long</c>-Prädikate weiter unten
    /// (<see cref="IsCCW"/>, <see cref="DeterminantSign"/>, <see cref="OtherCrossesLine"/> usw.).
    /// </summary>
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

    /// <summary>Rechnet einen ganzzahligen Rasterpunkt zurück in globale Gleitkomma-Koordinaten: <c>integerPoint * scaleToDouble + min</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> ToGlobalDouble(
        this Vector128<long> integerPoint,
        Vector128<double> min,
        Vector128<double> scaleToDouble)
    {
        Vector128<double> localDouble = Vector128.ConvertToDouble(integerPoint);
        return Vector128.FusedMultiplyAdd(localDouble, scaleToDouble, min);
    }

    /// <summary>
    /// Prüft, ob die Punkte a, b, c gegen den Uhrzeigersinn (CCW) orientiert sind, d. h. ob die
    /// 2D-Orientierungsdeterminante von (b-a) und (c-a) positiv ist.
    /// Überlaufsicher bei Rasterkoordinaten im garantierten Bereich <c>[0, Triangulation.MaxCoordinate]</c>:
    /// Das Zwischenergebnis von Multiplikation und Subtraktion bleibt dann mit einer Marge von ca.
    /// 1,7×10^10 knapp unterhalb von <see cref="long.MaxValue"/>. <c>Triangulation.MaxCoordinate</c> ist
    /// exakt darauf abgestimmt und darf nicht ohne erneute Prüfung dieser Rechnung vergrößert werden.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool IsCCW(Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        Vector128<long> ab = b - a;
        Vector128<long> ac = c - a;
        Vector128<long> acShuffled = Vector128.Shuffle(ac, MaskYX);
        Vector128<long> products = ab * acShuffled;
        return products.GetElement(0) > products.GetElement(1);
    }

    /// <summary>
    /// Liefert das Vorzeichen der 2D-Orientierungsdeterminante von a, b, c als -1, 0 oder +1
    /// (negativ = im Uhrzeigersinn, 0 = kollinear, positiv = gegen den Uhrzeigersinn).
    /// Überlaufsicher wie <see cref="IsCCW"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int DeterminantSign(Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        Vector128<long> ab = b - a;
        Vector128<long> ac = c - a;
        Vector128<long> acShuffled = Vector128.Shuffle(ac, MaskYX);
        Vector128<long> products = ab * acShuffled;
        return products.GetElement(0).CompareTo(products.GetElement(1));
    }

    /// <summary>
    /// Prüft, ob sich die Strecke [otherSrc, otherTgt] und die Strecke [src, tgt] echt kreuzen, inklusive
    /// Kollinearitäts-/Endpunkt-Sonderfällen über <see cref="IsPointOnSegment"/>. Teilen sich beide Strecken
    /// einen Endpunkt, wird sofort <c>false</c> geliefert, da das keine echte Kreuzung darstellt.
    /// Überlaufsicher wie <see cref="IsCCW"/> (jede der vier Teil-Determinanten bleibt einzeln innerhalb der Marge).
    /// </summary>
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

        // otherSrc/otherTgt müssen auf verschiedenen Seiten von [src,tgt] liegen (oder exakt auf der Linie).
        bool side1 = ((det1 ^ det2) < 0) ||
                     (det1 == 0 && IsPointOnSegment(src, tgt, otherSrc)) ||
                     (det2 == 0 && IsPointOnSegment(src, tgt, otherTgt));

        // src/tgt müssen auf verschiedenen Seiten von [otherSrc,otherTgt] liegen.
        bool side2 = (det3 ^ det4) < 0;

        return side1 && side2;
    }

    /// <summary>Prüft komponentenweise, ob p innerhalb der Bounding-Box von p1 und p2 liegt (setzt Kollinearität mit p1-p2 voraus).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool IsPointOnSegment(Vector128<long> p1, Vector128<long> p2, Vector128<long> p)
    {
        Vector128<long> min = Vector128.Min(p1, p2);
        Vector128<long> max = Vector128.Max(p1, p2);

        var geqMin = ~Vector128.LessThan(p, min);
        var leqMax = ~Vector128.GreaterThan(p, max);

        return (geqMin & leqMax).ExtractMostSignificantBits() == 0b11;
    }

    /// <summary>Prüft, ob die Strecke [bSrc, bTgt] vollständig auf derselben Trägergeraden liegt wie [aSrc, aTgt].</summary>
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

    /// <summary>
    /// Vergleicht die Richtungen der Kanten [aSrc,aTgt] und [bSrc,bTgt]: <paramref name="sameDirection"/> gibt an,
    /// ob ihr Skalarprodukt positiv ist (spitzer Winkel zwischen den Richtungsvektoren); der Rückgabewert ist das
    /// Vorzeichen ihres Kreuzprodukts (-1/0/+1, analog zu <see cref="DeterminantSign"/>).
    /// <paramref name="sameDirection"/> wird bewusst als Vergleich <c>dot.x &gt; -dot.y</c> statt als Summe
    /// <c>dot.x + dot.y &gt; 0</c> berechnet, um die Addition zweier bereits knapp bemessener
    /// <c>long</c>-Zwischenwerte (siehe <see cref="IsCCW"/>) zu vermeiden.
    /// </summary>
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

    /// <summary>
    /// Berechnet den Schnittpunkt zweier Strecken [aSrc,aTgt] und [bSrc,bTgt] und liefert ihn direkt
    /// als auf das Integer-Gitter gerundeten <see cref="Vector128{T}"/>-Punkt entlang [bSrc,bTgt].
    /// Liefert <c>false</c>, wenn die Strecken parallel sind oder der Schnittpunkt außerhalb einer der
    /// beiden Strecken liegt. Die Rundung erfolgt exakt im <see cref="Int128"/>-Bereich mit Banker's Rounding.
    /// </summary>
    /// <remarks>
    /// Die Determinante (<c>det</c>/<c>numA</c>/<c>numB</c>, ein 2D-Kreuzprodukt zweier Kantendeltas)
    /// wird bewusst in <see cref="Int128"/> statt <c>long</c> berechnet -- ein reines
    /// <c>long</c>-Kreuzprodukt kann bei einer hinreichend langen Kante überlaufen (Nutzer-Fund,
    /// 18. Juli 2026: <c>System.OverflowException</c> in <c>SolidMesh.TryInsertSteinerPointOnEdge</c>,
    /// ausgelöst über diese Funktion beim Steiner-Punkt-Einfügen an 6 realen <c>DDn</c>-Gebäuden).
    /// Auffällig: die anschließende Positionsberechnung nutzte bereits vorher <see cref="Int128"/>/
    /// <see cref="UInt128"/> -- nur die Determinante selbst hatte diese Absicherung noch nicht, obwohl
    /// sie als Produkt zweier Deltas betragsmäßig am ehesten wächst. Reine Konsistenzangleichung an
    /// das bereits etablierte Muster, keine Verhaltensänderung für Fälle, die vorher nicht überliefen.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool TryGetRoundedIntersection(
        Vector128<long> aSrc, Vector128<long> aTgt,
        Vector128<long> bSrc, Vector128<long> bTgt,
        out Vector128<long> roundedPoint)
    {
        Vector128<long> dA = aTgt - aSrc;
        Vector128<long> dB = bTgt - bSrc;
        Vector128<long> dS = bSrc - aSrc;

        Int128 dAx = dA.GetElement(0), dAy = dA.GetElement(1);
        Int128 dBx = dB.GetElement(0), dBy = dB.GetElement(1);
        Int128 dSx = dS.GetElement(0), dSy = dS.GetElement(1);

        // Dieselben drei 2D-Kreuzprodukte wie zuvor (dB×dA, dB×dS, dA×dS), nur skalar in Int128 statt
        // per Vector128-SIMD-Shuffle/Multiply in long -- bei nur drei Skalarprodukten je Aufruf lohnt
        // die SIMD-Verpackung ohnehin kaum, exakte Breite ist hier wichtiger (siehe Typ-Doku oben).
        Int128 det = (dBx * dAy) - (dBy * dAx);
        Int128 numA = (dBx * dSy) - (dBy * dSx);
        Int128 numB = (dAx * dSy) - (dAy * dSx);

        if (det == 0)
        {
            roundedPoint = default;
            return false;
        }

        if (det < 0)
        {
            det = -det;
            numA = -numA;
            numB = -numB;
        }

        // Beide Parameter müssen im geschlossenen Intervall [0, det] liegen.
        if (numA < 0 || numA > det || numB < 0 || numB > det)
        {
            roundedPoint = default;
            return false;
        }

        long bSrcX = bSrc.GetElement(0);
        long bSrcY = bSrc.GetElement(1);
        long dxB = dB.GetElement(0);
        long dyB = dB.GetElement(1);

        long roundedX = RoundInt128ToLong(((Int128)bSrcX * det) + ((Int128)dxB * numB), det);
        long roundedY = RoundInt128ToLong(((Int128)bSrcY * det) + ((Int128)dyB * numB), det);

        roundedPoint = Vector128.Create(roundedX, roundedY);
        return true;
    }

    /// <summary>Rundet <paramref name="numerator"/> / <paramref name="denominator"/> exakt mit Banker's Rounding (ToEven, .5 → gerade).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static long RoundInt128ToLong(Int128 numerator, Int128 denominator)
    {
        Debug.Assert(denominator > 0);

        bool negative = numerator < 0;
        UInt128 absNum = negative ? (UInt128)(-numerator) : (UInt128)numerator;
        UInt128 den = (UInt128)denominator;

        UInt128 quotient = absNum / den;
        UInt128 remainder = absNum % den;

        UInt128 halfDen = den >> 1;
        bool roundUp;
        if (remainder < halfDen)
        {
            roundUp = false;
        }
        else if (remainder > halfDen)
        {
            roundUp = true;
        }
        else
        {
            // Exakt halb: auf gerade runden.
            roundUp = (quotient & 1) != 0;
        }

        if (roundUp)
            quotient += 1;

        long result = (long)quotient;
        return negative ? -result : result;
    }

    /// <summary>
    /// Delaunay-InCircle-Test: prüft, ob p innerhalb des Umkreises des Dreiecks a-b-c liegt und die
    /// gemeinsame Kante der beiden angrenzenden Dreiecke deshalb geflippt werden muss.
    /// Rechnet vollständig in <see cref="Int128"/>, um bei Koordinaten im maximal möglichen Rasterbereich
    /// (<c>[0, Triangulation.MaxCoordinate]</c>) keinen Überlauf zu riskieren: Die Kantenlängenquadrate
    /// (lenA/B/C) passen noch knapp in <c>long</c> (daher erfolgt der Cast erst nach <c>Vector128.Dot</c>),
    /// die anschließenden Produkte lenX*minorX benötigen dagegen tatsächlich die vollen 128 Bit.
    /// Die Umformung <c>pos = lenA*minorA + lenC*minorC</c>, <c>neg = lenB*minorB</c>, <c>pos &gt; neg</c>
    /// ist äquivalent zur klassischen Formel <c>det = lenA*minorA - lenB*minorB + lenC*minorC &gt; 0</c>,
    /// vermeidet dabei aber die vorherige Auslöschung zwischen positiven und negativen Termen.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool MustFlipDelaunay(this Vector128<long> p, Vector128<long> a, Vector128<long> b, Vector128<long> c)
    {
        // 1. Relative Koordinaten berechnen
        Vector128<long> ad = a - p;
        Vector128<long> bd = b - p;
        Vector128<long> cd = c - p;

        // Längen komponentenweise in Int128 überführen (überlaufsicher)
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

        // Finale 3x3-Determinante als Vergleich statt als Differenz berechnet (siehe XML-Doc oben).
        var pos = (lenA * minorA) + (lenC * minorC);
        var neg = lenB * minorB;
        return pos > neg;
    }

    /// <summary>
    /// Berechnet das 3D-Kreuzprodukt zweier Vektoren rein über SIMD-Shuffles und ein FMA, ohne eigene
    /// Vektorklasse. Die W-Komponente des Ergebnisses ist undefiniert/irrelevant.
    /// </summary>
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

    public static Vector256<double> Perp(this Vector256<double> normal)
    {
        double nx = normal.GetElement(0);
        double ny = normal.GetElement(1);
        double nz = normal.GetElement(2);

        // Singulärer Punkt: Wenn die Normale fast genau auf der negativen Z-Achse liegt
        if (nz < -0.9999999)
        {
            // Fallback für die exakte Gegenrichtung
            return Vector256.Create(0.0, -1.0, 0.0, 0.0);
        }

        // Die Frisvad/Jönsson-Formel für eine perfekt stetige orthogonale Achse
        double a = 1.0 / (1.0 + nz);
        double b = -nx * ny * a;

        // Das Ergebnis ist garantiert normalisiert, wenn 'normal' normalisiert war!
        return Vector256.Create(1.0 - (nx * nx * a), b, -nx, 0.0);
    }

    /// <summary>
    /// Normalisiert den 2D-Vektor (x, y) numerisch robust: Division stets durch die betragsgrößere
    /// Komponente, um Überlauf bzw. Auslöschung bei sehr unterschiedlichen Größenordnungen von x und y
    /// zu vermeiden. Liefert zusätzlich die ursprüngliche Länge über <paramref name="length"/>.
    /// </summary>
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

    /// <summary>Berechnet die doppelte, vorzeichenbehaftete Fläche des von a und b aufgespannten Parallelogramms (2D-Kreuzprodukt a.x*b.y - a.y*b.x).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double Area2(this Vector128<double> a, Vector128<double> b)
    {
        Vector128<double> bShuffled = Vector128.Shuffle(b, MaskYX);
        Vector128<double> products = a * bShuffled;
        Vector128<double> preparedForSum = products ^ SignFlipY;
        return Vector128.Sum(preparedForSum);
    }

    /// <summary>Liefert den um 90° gegen den Uhrzeigersinn gedrehten (senkrechten) Vektor: (x,y) → (-y,x).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<double> Perp(this Vector128<double> v)
    {
        Vector128<double> shuffled = Vector128.Shuffle(v, MaskYX);
        return shuffled ^ SignFlipX;
    }

    /// <summary>
    /// Berechnet die Fläche eines planaren 3D-Polygons über die Gaußsche Trapezformel, projiziert auf die
    /// Koordinatenebene, die am wenigsten senkrecht zur Ebenennormale <paramref name="normal"/> steht
    /// (die betragsgrößte Komponente von <paramref name="normal"/> bestimmt die zu ignorierende Achse),
    /// und rechnet über die entsprechende Normalen-Komponente auf die tatsächliche 3D-Fläche zurück.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CalculatePolygonArea(ReadOnlySpan<Vector256<double>> points, Vector256<double> normal)
    {
        if (points.Length < 3) return 0.0;

        // 1. Dominante Achse der Normale bestimmen (größter Absolutwert)
        double nx = Math.Abs(normal[0]);
        double ny = Math.Abs(normal[1]);
        double nz = Math.Abs(normal[2]);

        double area2D = 0.0;
        int prev = points.Length - 1;

        // 2. Fallunterscheidung nach dominanter Achse (Projektion auf Koordinatenebene)
        if (nz >= nx && nz >= ny)
        {
            // Projektion auf die X-Y-Ebene (Z wird ignoriert)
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
            // Projektion auf die X-Z-Ebene (Y wird ignoriert)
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
            // Projektion auf die Y-Z-Ebene (X wird ignoriert)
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

    /// <summary>
    /// Prüft, ob p echt (unter Berücksichtigung von <see cref="Precision.PointThreshold"/>) zwischen a und b
    /// auf der Trägergeraden von a-b liegt – d. h. weder mit a/b zusammenfällt noch außerhalb des Segments liegt.
    /// </summary>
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

    /// <summary>
    /// Erweiterter Kollinearitätstest für die Kanten-Merge-Logik: Prüft, ob p auf
    /// dem Strahl von a durch b liegt (auch über b hinaus), und liefert zusätzlich das Längenquadrat
    /// von a nach p sowie über <paramref name="swapped"/>, ob p weiter von a entfernt ist als b
    /// (dann wird p statt b als neue Referenzlänge für nachfolgende Vergleiche verwendet).
    /// <paramref name="abSq"/> wird als bereits bekanntes Längenquadrat von a-b übergeben, um es nicht bei
    /// jedem Aufruf neu berechnen zu müssen.
    /// </summary>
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
}

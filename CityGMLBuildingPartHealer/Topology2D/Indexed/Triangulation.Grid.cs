using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

public sealed partial class Triangulation
{
    /// <summary>
    /// Maximal darstellbare Ganzzahl-Koordinate im Raster. Bewusst knapp unter
    /// <see cref="int.MaxValue"/>: die exakten Orientierungs-/Schnitttests rechnen überlauffrei in
    /// <c>long</c>/<c>Int128</c> bei Koordinaten in <c>[0, MaxCoordinate]</c> mit einer Marge —
    /// <b>den Wertebereich nicht ohne Prüfung dieser Rechnung vergrößern</b>.
    /// <see cref="TryDetermineGridScale"/> erzwingt diese Grenze aktiv, unabhängig von der
    /// tatsächlichen räumlichen Ausdehnung der Eingabegeometrie.
    /// </summary>
    public const int MaxCoordinate = int.MaxValue - 1;

    /// <summary>
    /// Bestimmt den Skalierungsfaktor vom globalen Gleitkomma-Koordinatenraum auf das
    /// Ganzzahl-Raster: standardmäßig 10× feiner als <paramref name="tolerance"/>, aber
    /// automatisch verringert, falls die räumliche Ausdehnung sonst <see cref="MaxCoordinate"/>
    /// überschreiten würde. Ist selbst der verringerte Faktor noch gröber als die geforderte
    /// Toleranz, ist die Geometrie schlicht zu groß für den verfügbaren Ganzzahl-Zahlenraum und
    /// die Methode liefert <c>false</c> statt einer unbrauchbar groben Rasterung.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDetermineGridScale(
        Vector128<double> min,
        Vector128<double> max,
        double tolerance,
        out Vector128<double> scaleToInteger,
        out Vector128<double> scaleToDouble,
        out double deduplicationTolerance)
    {
        // 1. Die echte Ausdehnung (Breite und Höhe) im Raum parallel berechnen
        Vector128<double> size = max - min;
        double sizeX = size.GetElement(0);
        double sizeY = size.GetElement(1);

        // 2. Wunsch-Skalierung berechnen (10-mal feiner als die Toleranz)
        // Beispiel: Toleranz 0.001 m -> Wunsch-Zellengröße 0.0001 m -> Faktor 10000.0
        double targetScale = 1.0 / (tolerance / 10.0);

        // 3. Prüfen, ob die größte Ausdehnung mit dieser Skalierung das Int32-Limit sprengt
        double maxExtent = Math.Max(sizeX, sizeY);

        if (maxExtent * targetScale > MaxCoordinate)
        {
            // Die Geometrie ist zu groß für den Wunsch-Faktor!
            // Wir versuchen dynamisch den maximal erlaubten Faktor für dieses Polygon zu berechnen:
            targetScale = MaxCoordinate / maxExtent;

            // Sicherheitsprüfung: Ist dieser Notfall-Faktor immer noch feiner oder gleich der Toleranz?
            // Wenn das Raster gröber als die Toleranz werden müsste, versagt das System.
            if (targetScale < (1.0 / tolerance))
            {
                scaleToInteger = Vector128<double>.Zero;
                scaleToDouble = Vector128<double>.Zero;
                deduplicationTolerance = 0.0;
                return false; // Polygon ist schlicht zu riesig für diesen Zahlenraum
            }
        }

        // 4. Die finalen Ausgabeparameter im Register und als Skalar aufbauen
        scaleToInteger = Vector128.Create(targetScale);
        scaleToDouble = Vector128.Create(1.0 / targetScale);

        // Die Toleranz umgerechnet in Gittereinheiten für DeduplicateAndSortFirstFace
        deduplicationTolerance = tolerance * targetScale;

        return true;
    }

    /// <summary>
    /// Dedupliziert Rasterpunkte per Union-Find (jeder Cluster behält seinen ersten
    /// Originalpunkt, keine Mittelung) und bringt anschließend die ersten drei eindeutigen Punkte
    /// in eine deterministische, garantiert CCW-orientierte und nicht-kollineare Reihenfolge —
    /// die Grundlage für das Startdreieck der Triangulation in <see cref="TryCreate"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool DeduplicateAndSortFirstFace(
        ReadOnlySpan<Vector128<double>> inputPoints,
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        double deduplicationTolerance,
        out Vector128<long>[] finalVertices,
        out int[] mapping)
    {
        int vertexCount = inputPoints.Length;
        mapping = new int[vertexCount];
        if (vertexCount < 3)
        {
            finalVertices = [];
            return false;
        }

        // 1. Alle Punkte mithilfe der vorbereiteten Werte in das feine Integer-Gitter konvertieren
        // Nutzt die optimierte ToIntegerGrid-Logik parallel im Register
        var gridPoints = new Vector128<long>[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            gridPoints[i] = inputPoints[i].ToIntegerGrid(min, scaleToInteger);
        }

        // Toleranz quadratisch im Integer-Raum (Gittereinheiten) berechnen
        long toleranceUnits = (long)deduplicationTolerance;
        long toleranceUnitsSq = toleranceUnits * toleranceUnits;

        // 2. Union-Find (Disjoint Set) Strukturen mieten (GC-Schonung)
        int[] parents = ArrayPool<int>.Shared.Rent(vertexCount);
        int[] sizes = ArrayPool<int>.Shared.Rent(vertexCount);
        int[] rootToNext = ArrayPool<int>.Shared.Rent(vertexCount);

        int uniqueCount = 0;
        var uniqueVertices = new Vector128<long>[vertexCount];
        try
        {
            for (int i = 0; i < vertexCount; i++)
            {
                parents[i] = i;
                sizes[i] = 1;
            }

            // 3. Cluster im Integer-Raum bestimmen (O(N²) - bei max. 280 Punkten unter 1µs!)
            // Die Eingabepunkte sind bereits global dedupliziert; Cluster entstehen hier nur
            // noch in seltenen Grenzfällen der 2D-Projektion.
            for (int i = 0; i < vertexCount; i++)
            {
                var pI = gridPoints[i];
                for (int j = 0; j < i; j++)
                {
                    var diff = pI - gridPoints[j];
                    long distSq = Vector128.Dot(diff, diff);

                    if (distSq <= toleranceUnitsSq)
                    {
                        Union(parents, sizes, i, j);
                    }
                }
            }

            // 4. Eindeutige Indizes vergeben; als Repräsentant behält jeder Cluster den
            //    ERSTEN Originalpunkt (keine Mittelung — Originalkoordinaten bleiben erhalten)
            Array.Fill(rootToNext, -1);

            for (int i = 0; i < vertexCount; i++)
            {
                int root = FindRoot(parents, i);
                if (rootToNext[root] < 0)
                {
                    uniqueVertices[uniqueCount] = gridPoints[i];
                    rootToNext[root] = uniqueCount++;
                }

                mapping[i] = rootToNext[root]; // Mapping für das Dreiecksnetz
            }
        }
        finally
        {
            // Ressourcen auch bei einer Exception sauber an den Pool zurückgeben
            ArrayPool<int>.Shared.Return(parents);
            ArrayPool<int>.Shared.Return(sizes);
            ArrayPool<int>.Shared.Return(rootToNext);
        }

        finalVertices = uniqueCount == vertexCount
            ? uniqueVertices
            : uniqueVertices[..uniqueCount];

        // ==========================================
        // ERWEITERUNG: Erstes Face stabil aufbauen
        // ==========================================
        if (uniqueCount < 3)
        {
            // Sonderfall: Nicht genug eindeutige Punkte für ein Dreieck
            return false;
        }

        // 6. Suchen des ersten nicht-kollinearen dritten Punktes
        int nonCollinearIdx = -1;
        int detSign = -1;
        var p0 = finalVertices[0];
        var p1 = finalVertices[1];

        for (int i = 2; i < uniqueCount; i++)
        {
            if ((detSign = DeterminantSign(p0, p1, finalVertices[i])) != 0)
            {
                nonCollinearIdx = i;
                break;
            }
        }

        // Falls alle Punkte im Polygon kollinear sind (Sonderfall/Fehlerhafte Geometrie)
        if (nonCollinearIdx == -1)
        {
            return false;
        }

        // 7. Array-Plätze tauschen (Index 2 mit dem gefundenen nonCollinearIdx)
        if (nonCollinearIdx != 2)
        {
            (finalVertices[nonCollinearIdx], finalVertices[2]) = (finalVertices[2], finalVertices[nonCollinearIdx]);

            // Mapping-Array aktualisieren: Jede 2 wird zu nonCollinearIdx und umgekehrt
            for (int i = 0; i < vertexCount; i++)
            {
                if (mapping[i] == 2) mapping[i] = nonCollinearIdx;
                else if (mapping[i] == nonCollinearIdx) mapping[i] = 2;
            }
        }

        // 8. Orientierung prüfen: Wenn negativ (Uhrzeigersinn), dann Index 0 und 1 tauschen
        if (detSign < 0)
        {
            (finalVertices[1], finalVertices[0]) = (finalVertices[0], finalVertices[1]);

            // Mapping-Array aktualisieren: Jede 0 wird zu 1 und jede 1 zu 0
            for (int i = 0; i < vertexCount; i++)
            {
                if (mapping[i] == 0) mapping[i] = 1;
                else if (mapping[i] == 1) mapping[i] = 0;
            }
        }

        return true;
    }

    /// <summary>
    /// Design Break „Solid-weite Dreiecksstruktur" Stufe 1: feste Rasterskala <c>10^Decimals</c> statt
    /// der dynamisch pro Fläche berechneten <see cref="TryDetermineGridScale"/>-Skala. Semantisch
    /// sauberer als die heutige „10× feiner als PointThreshold"-Herleitung — <c>Decimals</c> spiegelt
    /// die tatsächliche Auflösung der Eingangsdaten wider (eine Healer-Toleranz wie
    /// <see cref="Precision.PointThreshold"/> ist dafür kein Auflösungs-Maßstab). Ermöglicht dauerhaft
    /// gespeicherte 2D-Koordinaten (Stufe 2): eine feste Skala macht sie stabil gegenüber wachsenden
    /// Punktsets (kein Fremdpunkt erzwingt mehr eine Neuskalierung des Bestands, siehe
    /// <see cref="TryRehost"/>-Doku „wächst der Punktkreis... wird automatisch neu skaliert").
    /// <paramref name="localPoints2d"/> und <paramref name="origin"/> müssen im SELBEN, bereits
    /// projizierten lokalen 2D-Raum liegen (z. B. <c>IPlane.ProjectToLocal</c>-Ausgabe); Validierung
    /// prüft je Punkt <c>|point - origin| × Skala ≤ MaxCoordinate</c> -- bei Verletzung liefert diese
    /// Methode <c>false</c> (Fallback des Aufrufers auf <see cref="TryDetermineGridScale"/>, KEIN
    /// stiller Fehlschlag, siehe <see cref="FixedGridScaleDiagnostics"/>). In der Praxis
    /// (<c>Decimals=3</c>, reale Gebäudeteile deutlich unter 1 km Ausdehnung) mit großem
    /// Sicherheitsabstand nie ein Risiko -- <c>Decimals</c> ist aber bis 9 zulässig
    /// (<see cref="Precision"/>-Konstruktor), bei sehr hoher Auflösung + sehr großer Fläche MUSS der
    /// Fallback greifen können.
    /// </summary>
    internal static bool TryDetermineFixedGridScale(
        ReadOnlySpan<Vector128<double>> localPoints2d,
        Vector128<double> origin,
        int decimals,
        out Vector128<double> scaleToInteger,
        out Vector128<double> scaleToDouble,
        out double deduplicationTolerance,
        double pointThreshold)
    {
        double fixedScaleValue = Math.Pow(10, decimals);
        scaleToInteger = Vector128.Create(fixedScaleValue);
        scaleToDouble = Vector128.Create(1.0 / fixedScaleValue);
        deduplicationTolerance = pointThreshold * fixedScaleValue;

        double maxAbsCoord = 0;
        foreach (var p in localPoints2d)
        {
            var d = p - origin;
            maxAbsCoord = Math.Max(maxAbsCoord, Math.Max(Math.Abs(d.GetElement(0)), Math.Abs(d.GetElement(1))));
        }

        if (maxAbsCoord * fixedScaleValue > MaxCoordinate)
        {
#if DEBUG
            FixedGridScaleDiagnostics.OverflowFallback++;
#endif
            return false;
        }
#if DEBUG
        FixedGridScaleDiagnostics.Success++;
#endif
        return true;
    }

#if DEBUG
    /// <summary>Batch-Diagnose für <see cref="TryDetermineFixedGridScale"/>.</summary>
    public static class FixedGridScaleDiagnostics
    {
        public static int Success;
        public static int OverflowFallback;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation.TryDetermineFixedGridScale Diagnostics ===");
            Console.WriteLine($"  Erfolg: {Success}");
            Console.WriteLine($"  Ueberlauf-Fallback auf dynamische Skala noetig: {OverflowFallback}");
        }
    }
#endif

    /// <summary>Union-Find "Find" mit Pfadkompression.</summary>
    private static int FindRoot(int[] parents, int i)
    {
        while (i != parents[i])
        {
            parents[i] = parents[parents[i]]; // Path compression
            i = parents[i];
        }
        return i;
    }

    /// <summary>Union-Find "Union by Size" (kleinerer Baum hängt sich an den größeren, hält die Baumtiefe niedrig).</summary>
    private static void Union(int[] parents, int[] sizes, int i, int j)
    {
        int rootI = FindRoot(parents, i);
        int rootJ = FindRoot(parents, j);
        if (rootI != rootJ)
        {
            if (sizes[rootI] < sizes[rootJ])
            {
                parents[rootI] = rootJ;
                sizes[rootJ] += sizes[rootI];
            }
            else
            {
                parents[rootJ] = rootI;
                sizes[rootI] += sizes[rootJ];
            }
        }
    }
}

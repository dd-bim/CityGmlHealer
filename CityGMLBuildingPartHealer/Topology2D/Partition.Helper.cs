using CityGmlGeometry;

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;


public sealed partial class Partition
{

    public static readonly Vector128<double> MaxGridLimit = Vector128.Create((double)(Partition.MaxCoordinate));

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDetermineGridScale(
        Vector128<double> min,
        Vector128<double> max,
        double tolerance,
        out Vector128<double> scaleToInteger,
        out Vector128<double> scaleToDouble,
        out double deduplicationTolerance,
        out Vector128<long> maxIntegerCoords)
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

        if (maxExtent * targetScale > (int.MaxValue - 1))
        {
            // Die Geometrie ist zu groß für den Wunsch-Faktor! 
            // Wir versuchen dynamisch den maximal erlaubten Faktor für dieses Polygon zu berechnen:
            targetScale = (int.MaxValue - 1) / maxExtent;

            // Sicherheitsprüfung: Ist dieser Notfall-Faktor immer noch feiner oder gleich der Toleranz?
            // Wenn das Raster gröber als die Toleranz werden müsste, versagt das System.
            if (targetScale < (1.0 / tolerance))
            {
                scaleToInteger = Vector128<double>.Zero;
                scaleToDouble = Vector128<double>.Zero;
                deduplicationTolerance = 0.0;
                maxIntegerCoords = Vector128<long>.Zero;
                return false; // Polygon ist schlicht zu riesig für diesen Zahlenraum
            }
        }

        // 4. Die finalen Ausgabeparameter im Register und als Skalar aufbauen
        scaleToInteger = Vector128.Create(targetScale);
        scaleToDouble = Vector128.Create(1.0 / targetScale);

        // Die Toleranz umgerechnet in Gittereinheiten für deine "DeduplicateAndAverage"-Methode
        deduplicationTolerance = tolerance * targetScale;

        // 5. Maximale Ganzzahlen-Koordinaten berechnen, die real auftreten werden
        // Wir skalieren die tatsächliche maximale Ausdehnung und runden sie mathematisch korrekt
        Vector128<double> scaledMax = size * scaleToInteger;
        Vector128<double> roundedMax = Vector128.Ceiling(scaledMax);
        maxIntegerCoords = Vector128.ConvertToInt64(roundedMax);

        return true;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static Vector128<long>[] DeduplicateAndAverage(
        ReadOnlySpan<Vector128<double>> inputPoints,
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        double deduplicationTolerance,
        out int[] mapping)
    {
        int vertexCount = inputPoints.Length;
        mapping = new int[vertexCount];
        if (vertexCount == 0) return [];

        // 1. Alle Punkte mithilfe der vorbereiteten Werte in das feine Integer-Gitter konvertieren
        // Nutzt deine optimierte ToIntegerGrid-Logik parallel im Register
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
        for (int i = 0; i < vertexCount; i++)
        {
            parents[i] = i;
            sizes[i] = 1;
        }

        // 3. Cluster im Integer-Raum bestimmen (O(N²) - bei max. 280 Punkten unter 1µs!)
        // Da wir mit den originalen Grid-Koordinaten vergleichen, bleibt die Metrik absolut starr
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

        // 4. Eindeutige Indizes vergeben und Schwerpunkte aufbauen
        int[] rootToNext = ArrayPool<int>.Shared.Rent(vertexCount);
        Array.Fill(rootToNext, -1);

        var sums = ArrayPool<Vector128<long>>.Shared.Rent(vertexCount);
        Array.Fill(sums, Vector128<long>.Zero);
        int[] counts = ArrayPool<int>.Shared.Rent(vertexCount);
        Array.Fill(counts, 0);

        int uniqueCount = 0;

        for (int i = 0; i < vertexCount; i++)
        {
            int root = FindRoot(parents, i);
            if (rootToNext[root] < 0)
            {
                rootToNext[root] = uniqueCount++;
            }

            int finalIdx = rootToNext[root];
            mapping[i] = finalIdx; // Mapping für dein Dreiecksnetz

            sums[finalIdx] += gridPoints[i];
            counts[finalIdx]++;
        }

        // 5. Die gemittelten finalen Integer-Punkte berechnen
        var finalVertices = new Vector128<long>[uniqueCount];
        for (int i = 0; i < uniqueCount; i++)
        {
            // Ganzzahl-Mittelung (Schwerpunktbildung im Grid)
            var avg = sums[i] / counts[i];
            finalVertices[i] = avg;
        }

        // Ressourcen wieder sauber an den Pool zurückgeben
        ArrayPool<int>.Shared.Return(parents);
        ArrayPool<int>.Shared.Return(sizes);
        ArrayPool<int>.Shared.Return(rootToNext);
        ArrayPool<Vector128<long>>.Shared.Return(sums);
        ArrayPool<int>.Shared.Return(counts);

        return finalVertices;
    }

    private static int FindRoot(int[] parents, int i)
    {
        while (i != parents[i])
        {
            parents[i] = parents[parents[i]]; // Path compression
            i = parents[i];
        }
        return i;
    }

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

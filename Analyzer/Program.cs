using CityGmlElements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using System.Runtime.Intrinsics;
using System.Text;

namespace Analyzer;

internal class Program
{
    static void Main(string[] args)
    {
        //string gmlFolderPath = @"E:\Arbeit\Starkregenzwilling\LOD2_citygml\Testklein";
        string gmlFolderPath = @"E:\Arbeit\Starkregenzwilling\LOD2_citygml\DDn";
        var precision = new Precision(3, 0.05, 0.02);


        //if (!Directory.Exists(gmlFolderPath))
        //{
        //    Console.WriteLine($"Error: Directory not found: {gmlFolderPath}");
        //    return;
        //}

        //var gmlFiles = Directory.GetFiles(gmlFolderPath, "*.gml");
        //if (gmlFiles.Length == 0)
        //{
        //    Console.WriteLine($"No GML files found in: {gmlFolderPath}");
        //    return;
        //}

        //Console.WriteLine($"Found {gmlFiles.Length} GML file(s).");

        //foreach (var gmlFile in gmlFiles)
        //{
        //    Console.WriteLine();
        //    Console.WriteLine($"Processing: {Path.GetFileName(gmlFile)}");
        //    var cityGmlFile = ReadCityGml.ReadCityGmlFile(precision, gmlFile, ["1000", "1100", "9998"]);
        //    var sb = new StringBuilder();
        //    var singleIndices = new BitSet();
        //    var surfaceSingles = new BitSet();
        //    foreach (var building in cityGmlFile.Buildings)
        //    {
        //        sb.Clear();
        //        sb.AppendLine($"  Building: {building.GmlId}");
        //        foreach (var buildingPart in building.BuildingParts)
        //        {
        //            if (buildingPart.BuildingPartErrors != BuildingPartError.None)
        //                continue;

        //            sb.AppendLine($"    BuildingPart: {buildingPart.PartGmlId}");
        //            var surfaceIndizes = new int[buildingPart.Surfaces.Length + 1];
        //            var points = new Vector256<double>[buildingPart.PointCount];
        //            int pointIndex = 0;

        //            for (int i = 0; i < buildingPart.Surfaces.Length; i++)
        //            {
        //                var surface = buildingPart.Surfaces[i];
        //                surfaceIndizes[i] = pointIndex;
        //                surfaceIndizes[i + 1] = pointIndex + surface.PointCount;
        //                for (int j = 0; j < surface.Polygons.Length; j++)
        //                {
        //                    var polygon = surface.Polygons[j];
        //                    for (int k = 0; k < polygon.LinearRings.Length; k++)
        //                    {
        //                        var ring = polygon.LinearRings[k];
        //                        ring.Points.CopyTo(points, pointIndex);
        //                        pointIndex += ring.Points.Length;
        //                    }
        //                }
        //            }


        //            if (!Deduplication.Deduplicate3d(points,
        //                precision.Decimals, precision.PointThreshold,
        //                buildingPart.Min, buildingPart.Max,
        //                out var mappingArray))
        //            {
        //                sb.AppendLine("    Deduplication failed for this building part.");
        //                Console.WriteLine(sb.ToString());
        //                continue;
        //            }

        //            // mappingArray überprüfen ob es indizes nur einmal gibt
        //            var indicesCount = new Dictionary<int, int>(points.Length);
        //            foreach (var idx in mappingArray)
        //            {
        //                indicesCount[idx] = !indicesCount.TryGetValue(idx, out var count) ? 1 : count + 1;
        //            }

        //            singleIndices.Clear();
        //            foreach (var kvp in indicesCount)
        //            {
        //                if (kvp.Value == 1)
        //                {
        //                    singleIndices.Add(kvp.Key);
        //                    sb.AppendLine($"    Unique index: {kvp.Key} appears only once in mappingArray.");
        //                }
        //            }
        //            if (singleIndices.IsEmpty) continue;

        //            for (int i = 0; i < buildingPart.Surfaces.Length; i++)
        //            {
        //                var surface = buildingPart.Surfaces[i];
        //                int start = surfaceIndizes[i];
        //                int end = surfaceIndizes[i + 1];
        //                surfaceSingles.Clear();
        //                for (int j = start; j < end; j++)
        //                {
        //                    if(singleIndices.Contains(j))
        //                        surfaceSingles.Add(j);
        //                }
        //                if (surfaceSingles.IsEmpty) continue;

        //                if(!FitPlaneFromOriginalPoints(surface.SurfaceType, precision, start, end, points, mappingArray, out var plane))
        //                {
        //                    sb.AppendLine($"    Surface {surface.GmlId} ({surface.SurfaceType}) could not fit a plane for index: {surfaceSingles}.");
        //                    continue;
        //                }


        //                foreach (var idx in surfaceSingles)
        //                {
        //                    if(idx == start)
        //                    {
        //                        sb.AppendLine($"    Surface {surface.GmlId} ({surface.SurfaceType}) has unique point at index {idx} which is the first point of the surface.");
        //                        continue;
        //                    }
        //                    var prev = plane.ProjectToLocal(points[idx - 1]);
        //                    var curr = plane.ProjectToLocal(points[idx]);
        //                    var next = plane.ProjectToLocal(points[start + ((idx - start + 1) % (end - start))]);

        //                    var dist = DistancePointToLine2d(prev, next, curr);

        //                    if(dist <= precision.PointThreshold)
        //                    {
        //                        sb.AppendLine($"    Surface {surface.GmlId} ({surface.SurfaceType}) has unique point at index {idx} but distance {dist:F6} to line is within threshold, ignoring.");
        //                        continue;
        //                    }

        //                    sb.AppendLine($"    Surface {surface.GmlId} ({surface.SurfaceType}) has unique point at index {idx} with distance {dist:F6} to line.");
        //                }


        //            }


        //            if(singleIndices.Any)
        //                Console.WriteLine(sb.ToString());
        //        }
        //    }
        //}


        Console.WriteLine("done");
    }

    public static double DistancePointToLine2d(
        Vector128<double> a,
        Vector128<double> b,
        Vector128<double> p)
        {
        // Richtungsvektor der Geraden: ab = b - a
        Vector128<double> ab = b - a;

        // Prüfen, ob a und b identisch sind (Länge der Linie nahe 0)
        double abLenSq = Vector128.Dot(ab, ab);
        if (abLenSq < 1e-12)
        {
            // Fallback: Abstand zum Punkt a berechnen
            Vector128<double> apFallback = p - a;
            return Math.Sqrt(Vector128.Dot(apFallback, apFallback));
        }

        // Vektor vom Startpunkt zum Testpunkt: ap = p - a
        Vector128<double> ap = p - a;

        // Projektionsfaktor t auf die unendliche Gerade berechnen
        // t = (ap . ab) / |ab|^2
        double t = Vector128.Dot(ap, ab) / abLenSq;

        // Der nächstgelegene Punkt auf der unendlichen Geraden ist: p_line = a + t * ab
        Vector128<double> pLine = a + ab * t;

        // Der orthogonale Differenzvektor von pLine zu p
        Vector128<double> diff = p - pLine;

        // Die Länge dieses Differenzvektors ist der gesuchte Abstand
        return Math.Sqrt(Vector128.Dot(diff, diff));
    }

    public static bool FitPlaneFromOriginalPoints(
        CityGmlElements.Elements.SurfaceType surfaceType,
        Precision precision,      // Deine Präzisionseinstellungen
        int firstIndex,       // Die Indizes dieses Polygons im inputPoints-Array
        int endIndex,         // Ende der Indizes dieses Polygons im inputPoints-Array
        ReadOnlySpan<Vector256<double>> inputPoints,    // Deine UNBERÜHRTEN Originalkoordinaten
        ReadOnlySpan<int> mappingArray,                 // Das Ergebnis deiner Deduplicate3d-Methode
        out Plane plane)
    {
        int numOrigPoints = endIndex - firstIndex;
        plane = default;
        if (numOrigPoints < 3) return false;

        // Da wir pro eindeutiger globaler ID nur ein Gewicht von 1.0 wollen,
        // sammeln wir die eindeutigen IDs und deren intern gemittelte Koordinaten.
        // Ein einfaches Stackalloc reicht hier völlig aus (Polygone haben selten >128 Ecken)
        Span<int> uniqueIdsInPoly = stackalloc int[numOrigPoints];
        Span<Vector256<double>> uniqueCoordsInPoly = stackalloc Vector256<double>[numOrigPoints];
        Span<int> idCounts = stackalloc int[numOrigPoints];
        int uniqueCount = 0;

        var seenIds = new BitSet(numOrigPoints);

        for (int i = 0; i < numOrigPoints; i++)
        {
            int origIdx = firstIndex + i;
            int globalId = mappingArray[origIdx];
            Vector256<double> pt = inputPoints[origIdx];

            // Prüfen, ob wir diese globale ID in diesem Polygon schon registriert haben
            int foundIdx = -1;
            for (int j = 0; j < uniqueCount; j++)
            {
                if (uniqueIdsInPoly[j] == globalId) { foundIdx = j; break; }
            }

            if (foundIdx >= 0)
            {
                // ID existiert schon in diesem Polygon -> Akkumulieren fürs interne Mitteln
                uniqueCoordsInPoly[foundIdx] += pt;
                idCounts[foundIdx]++;
            }
            else
            {
                // Neue ID für dieses Polygon
                uniqueIdsInPoly[uniqueCount] = globalId;
                uniqueCoordsInPoly[uniqueCount] = pt;
                idCounts[uniqueCount] = 1;
                seenIds.Add(uniqueCount);
                uniqueCount++;
            }
        }

        if(uniqueCount < 3)
        {
            // Nicht genügend eindeutige Punkte für eine Ebene
            return false;
        }

        // Finale gemittelte Koordinaten pro ID für dieses Polygon berechnen
        for (int i = 0; i < uniqueCount; i++)
        {
            uniqueCoordsInPoly[i] *= (1.0 / idCounts[i]);
        }

        var pointSpan = uniqueCoordsInPoly[..uniqueCount];

        return surfaceType switch
        {
            CityGmlElements.Elements.SurfaceType.Ground => PlaneFit.TryHorizontal(precision, pointSpan, seenIds, out plane),
            CityGmlElements.Elements.SurfaceType.Wall => PlaneFit.TryVertical(precision, pointSpan, seenIds, out plane),
            CityGmlElements.Elements.SurfaceType.Roof => PlaneFit.TryGeneral(precision, pointSpan, seenIds, out plane),
            _ => false
        };
    }


}

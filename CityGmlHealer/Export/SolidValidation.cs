using CityGmlElements.Elements;
using CityGmlElements.Quality;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using System.Globalization;
using System.Runtime.Intrinsics;

using Bounds = (long MinX, long MaxX, long MinY, long MaxY, long MinZ, long MaxZ);

namespace CityGmlHealer.Export;

/// <summary>
/// Nachprüfung der Solid-Validierungs-Invarianten (README.md, „Designziele") auf dem tatsächlich
/// EXPORTIERTEN <see cref="BuildingPart"/>-Ergebnis -- unabhängig vom internen <c>SolidMesh</c>-
/// Zustand, damit auch Export-eigene Fehler (Ring-Sammlung, Loch-Zuordnung, Dreiecks-Export) erfasst
/// werden. Läuft in JEDER Build-Konfiguration, nicht nur im DEBUG-Build: der dokumentierte
/// Produktionspfad ist Release/ReadyToRun, ein als erfolgreich gemeldetes BuildingPart muss also
/// auch dort tatsächlich korrekt sein.
/// Prüft: (1) water-tight, (2) konsistente Außenorientierung, (3) Planarität der Polygon-Surfaces,
/// (5) keine Volumenüberlappung zwischen den Solid-Komponenten desselben Eingabe-BuildingParts
/// (Invariante 4 ist bereits durch <see cref="SurfaceExport"/> selbst erzwungen).
/// </summary>
internal static class SolidValidation
{
    /// <summary><paramref name="AdeIssue"/> trägt den standardisierten Quality ADE-/val3dity-Fehlercode
    /// samt fallspezifischer Parameter (Kantenposition, Abstand, Overlap-Muster) -- er wird vom Aufrufer
    /// ZUSÄTZLICH zum generischen <c>GE_BP_HEALING_FAILED</c>-Wrapper an das Ergebnis gehängt.</summary>
    internal readonly record struct SolidValidationFailure(
        HealingFailureReason Reason, int PartIndex = -1, int SurfaceIndex = -1, int OtherPartIndex = -1,
        QualityIssue? AdeIssue = null);

    private readonly record struct VertexKey(long X, long Y, long Z) : IComparable<VertexKey>
    {
        public int CompareTo(VertexKey other)
        {
            int c = X.CompareTo(other.X);
            if (c != 0) return c;
            c = Y.CompareTo(other.Y);
            return c != 0 ? c : Z.CompareTo(other.Z);
        }
    }

    public static bool TryValidate(
        in Precision precision, BuildingPart[] parts, out SolidValidationFailure failure)
    {
        failure = default;
        for (int partIndex = 0; partIndex < parts.Length; partIndex++)
        {
            if (!TryValidateWatertightAndOrientation(
                in precision, parts[partIndex], out var wtReason, out var wtIssue))
            {
                failure = new(wtReason, partIndex, AdeIssue: wtIssue);
                return false;
            }
            if (!TryValidatePlanarity(
                in precision, parts[partIndex], out var planarReason, out int surfaceIndex, out var planarIssue))
            {
                failure = new(planarReason, partIndex, surfaceIndex, AdeIssue: planarIssue);
                return false;
            }
        }
        if (!TryValidateNoOverlap(in precision, parts, out var overlapReason, out int a, out int b, out var overlapIssue))
        {
            failure = new(overlapReason, a, OtherPartIndex: b, AdeIssue: overlapIssue);
            return false;
        }
        return true;
    }

    private static string PartId(BuildingPart part) => part.PartGmlId ?? part.BuildingGmlId;

    /// <summary>Absolute Koordinate eines Rasterschlüssels (anchor-relativ gespeicherte Punkte) als
    /// lesbarer Parameterwert "x y z" -- macht ein Issue direkt im Viewer/GIS verortbar.</summary>
    private static string FormatKey(VertexKey key, Vector256<double> anchor, double scale)
    {
        FormattableString value =
            $"{anchor[0] + (key.X / scale)} {anchor[1] + (key.Y / scale)} {anchor[2] + (key.Z / scale)}";
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Invariante 1 + 2 aus EINEM gemeinsamen gerichteten Kantendurchlauf: jede ungeordnete Kante
    /// (Polygon-Ringkante ODER Dreieckskante einer TriangulatedSurface) muss GENAU zwei gerichtete
    /// Vorkommen haben, je eines in jede Richtung -- sonst offener Rand/nicht-mannigfaltig (1) oder
    /// widersprüchliche Orientierung (2).
    /// </summary>
    private static bool TryValidateWatertightAndOrientation(
        in Precision precision, BuildingPart part, out HealingFailureReason reason, out QualityIssue? adeIssue)
    {
        reason = HealingFailureReason.None;
        adeIssue = null;
        double scale = double.Exp10(precision.Decimals);
        var edges = new Dictionary<(VertexKey, VertexKey), (int Forward, int Backward)>();
        var points = part.Points.Span;

        foreach (var (surface, surfaceIndex, geometry, geometryIndex) in
            SurfaceExtensions.EnumerateSurfacesIdxAndGeometriesIdx(part.Surfaces))
        {
            int globalGeometryIndex = part.SurfaceGeometryIndices[surfaceIndex] + geometryIndex;
            int posListStart = part.GeometryPosListIndices[globalGeometryIndex];
            int posListEnd = part.GeometryPosListIndices[globalGeometryIndex + 1];
            for (int posList = posListStart; posList < posListEnd; posList++)
            {
                int start = part.PosListPointIndices[posList];
                int end = part.PosListPointIndices[posList + 1];
                int count = end - start;
                if (count < 3) continue; // degenerate Ringe/Dreiecke werden anderswo erkannt.
                for (int i = 0; i < count; i++)
                {
                    var a = ToKey(points[start + i], scale);
                    var b = ToKey(points[start + ((i + 1) % count)], scale);
                    AddEdge(edges, a, b);
                }
            }
        }

        foreach (var ((edgeA, edgeB), counts) in edges)
        {
            if (counts.Forward + counts.Backward == 2 && counts.Forward == 1)
                continue;
            // Kantenlage als absolute Koordinaten mitgeben -- das macht den Verstoß ohne erneuten
            // Analyzer-Lauf direkt im Viewer/GIS verortbar (Nutzer-Ziel: Abbruchanalyse soll die
            // Diagnose standardmäßig selbst liefern).
            QualityParameter[] edgeParameters =
            [
                new("edgeA", FormatKey(edgeA, part.Anchor, scale)),
                new("edgeB", FormatKey(edgeB, part.Anchor, scale)),
                new("faceCount", Invariant(counts.Forward + counts.Backward)),
            ];
            bool notClosed = counts.Forward + counts.Backward != 2;
            reason = notClosed ? HealingFailureReason.SolidNotWatertight : HealingFailureReason.SolidOrientationConflict;
            adeIssue = new QualityIssue(
                notClosed
                    ? (counts.Forward + counts.Backward > 2
                        ? QualityCodes.ShellNonManifoldEdge
                        : QualityCodes.ShellNotClosed)
                    : QualityCodes.ShellPolygonWrongOrientation,
                QualitySeverity.Error, QualityStage.Healing,
                new GeometryTarget(GeometryTargetKind.Edge, PartId(part)), edgeParameters);
            return false;
        }
        return true;
    }

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void AddEdge(
        Dictionary<(VertexKey, VertexKey), (int Forward, int Backward)> edges, VertexKey a, VertexKey b)
    {
        bool forwardDirection = a.CompareTo(b) <= 0;
        var key = forwardDirection ? (a, b) : (b, a);
        edges.TryGetValue(key, out var counts);
        edges[key] = forwardDirection
            ? (counts.Forward + 1, counts.Backward)
            : (counts.Forward, counts.Backward + 1);
    }

    private static VertexKey ToKey(Vector256<double> point, double scale) => new(
        (long)Math.Round(point[0] * scale, MidpointRounding.ToEven),
        (long)Math.Round(point[1] * scale, MidpointRounding.ToEven),
        (long)Math.Round(point[2] * scale, MidpointRounding.ToEven));

    /// <summary>
    /// Invariante 3: jede <see cref="GeometryType.Polygon"/>-Surface muss eben sein (max. Abstand
    /// <c>sqrt(3)/2 * Precision.DecimalsThreshold</c> von IRGENDEINER Ebene).
    /// <see cref="GeometryType.TriangulatedSurface"/>-Blöcke sind ausgenommen (jedes Dreieck trivial
    /// eben). Die Toleranz ist ein MAXIMALABSTAND (L∞), aber <see cref="PlaneFit.TryGeneral"/> (wie
    /// die interne Heilung) minimiert die SUMME der Fehlerquadrate (L2) -- das sind unterschiedliche
    /// Kriterien. Empirisch nachgerechnet (`DESNALK0q5003LKt`, 11 Punkte): die Kleinste-Quadrate-Ebene
    /// verletzt die Toleranz an einem Punkt mit 9,68e-4, obwohl eine ANDERE Ebene (Minimax, minimiert
    /// den maximalen statt den quadratischen Fehler) alle Punkte auf nur 6,80e-4 bringt -- die Fläche
    /// IST eben, die Kleinste-Quadrate-Ebene war nur nicht die beste verfügbare Referenz. Deshalb wird
    /// der Kleinste-Quadrate-Fit aus `PlaneFit.TryGeneral` hier nur als Startwert für eine lokale
    /// Pattern-Search-Verfeinerung (<see cref="RefineToMinimaxPlane"/>) verwendet, die die tatsächlich
    /// erreichbare maximale Abweichung minimiert.
    /// </summary>
    private static bool TryValidatePlanarity(
        in Precision precision, BuildingPart part, out HealingFailureReason reason, out int surfaceIndex,
        out QualityIssue? adeIssue)
    {
        reason = HealingFailureReason.None;
        surfaceIndex = -1;
        adeIssue = null;
        double maxOffset = HealingTolerances.ExportPlanarity(in precision);
        var points = part.Points.Span;

        var FailWith = static bool (
            out HealingFailureReason outReason, out int outIdx, out QualityIssue? outIssue,
            int i, Surface surface, double distance, double maxOffset,
            int ringCount, int posListCount, ReadOnlySpan<Vector256<double>> allPoints,
            Vector256<double> normal, double d, in Precision precision) =>
            {
                outReason = HealingFailureReason.SolidSurfaceNotPlanar;
                outIdx = i;
                outIssue = new QualityIssue(QualityCodes.PolygonNonPlanarDistance,
                    QualitySeverity.Error, QualityStage.Healing,
                    new GeometryTarget(GeometryTargetKind.Surface, surface.GmlId, SurfaceIndex: i),
                    [
                        new QualityParameter("distance", distance.ToString("0.######", CultureInfo.InvariantCulture)),
                new QualityParameter("maxDistance", maxOffset.ToString("0.######", CultureInfo.InvariantCulture)),
                    ]);

                if (Environment.GetEnvironmentVariable("DIAG_PLANARITY") == "1")
                    DumpPlanarityFailure(surface, i, ringCount, posListCount, allPoints, normal, d, distance, maxOffset, in precision);

                return false;
            };

        foreach (var (surface, surfaceIdx, geometry, geometryIdx) in SurfaceExtensions.EnumerateSurfacesIdxAndGeometriesIdx(part.Surfaces))
        {
            int geometryPosListStart = part.GeometryPosListIndices[surfaceIdx];
            for (int previousGeometryIndex = 0; previousGeometryIndex < geometryIdx; previousGeometryIndex++)
                geometryPosListStart += surface.Geometries[previousGeometryIndex].PosLists.Length;

            if (geometry.GeometryType != GeometryType.Polygon) continue;

            int posListStart = geometryPosListStart;
            int posListEnd = posListStart + geometry.PosLists.Length;
            if (posListEnd <= posListStart) continue;

            // Der Startwert der Ebene wird NUR aus dem Außenring (erster PosList) bestimmt -- ein
            // einzelner, geschlossener Ring. Die anschließende Minimax-Verfeinerung und die
            // Abstandsprüfung laufen dagegen über ALLE Punkte (Außenring UND Löcher) -- ein Loch muss
            // ja ebenfalls in der Flächenebene liegen.
            int ringStart = part.PosListPointIndices[posListStart];
            int ringEnd = part.PosListPointIndices[posListStart + 1];
            int ringCount = ringEnd - ringStart;
            if (ringCount < 3) continue;

            // Ein DREIECKIGER Außenring ohne Löcher ist -- genau wie ein TriangulatedSurface-Dreieck
            // -- trivial eben (jede Ebene durch drei nicht kollineare Punkte enthält alle drei exakt).
            // Ohne diese Ausnahme meldete `PlaneFit.TryVertical/TryHorizontal` hier falsche Verstöße:
            // beide erzwingen eine exakt vertikale/horizontale Ebene, die bei einer leicht schrägen,
            // aber dennoch trivial ebenen Wand/Bodenplatte nicht exakt durch alle drei Punkte geht
            // (empirisch an `DESNALK0q5003JVv`/`DESNALK0q5003LAT` bis zu ~9e-3 statt ~8,7e-4 Toleranz).
            if (ringCount == 3 && posListEnd - posListStart == 1) continue;

            var ringPoints = points.Slice(ringStart, ringCount);
            var candidates = new BitSet(ringCount);
            // Immer die allgemeine Kleinste-Quadrate-Ebene verwenden, nicht die SurfaceType-Dispatch
            // aus `InitialGeometry.TryFitPlane`: die achsenausgerichteten Spezialfälle (Ground=exakt
            // horizontal, Wall=exakt vertikal) sind eine bewusste Heilungs-Heuristik, um LOD2-Gebäude
            // zu kanonischen Formen hinzuzwingen -- für die reine Nachprüfung "liegt das schon
            // reparierte Ergebnis auf EINER Ebene" ist die Achsenannahme nicht Teil der Invariante und
            // erzwingt bei einer legitim leicht geneigten Fläche denselben Fehler wie oben.
            for (int k = 0; k < ringCount; k++) candidates.Set(k);
            if (!PlaneFit.TryGeneral(in precision, ringPoints, candidates, out var plane))
            {
                return FailWith(out reason, out surfaceIndex, out adeIssue, 
                    surfaceIdx, surface, double.NaN, maxOffset, ringCount, posListEnd - posListStart,
                    ringPoints, Vector256<double>.Zero, 0.0, in precision);
            }

            int pointEnd = part.PosListPointIndices[posListEnd];
            var allPoints = points[ringStart..pointEnd];
            var (normal, d) = RefineToMinimaxPlane(allPoints, plane.Normal);

            for (int p = ringStart; p < pointEnd; p++)
            {
                double distance = Math.Abs(Vector256.Dot(normal, points[p]) - d);
                if (distance > maxOffset)
                {
                    return FailWith(out reason, out surfaceIndex, out adeIssue, 
                        surfaceIdx, surface, distance, maxOffset, ringCount, posListEnd - posListStart,
                        allPoints, normal, d, in precision);
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Verfeinert eine Startnormale (z. B. aus einem Kleinste-Quadrate-Fit) per Pattern-Search
    /// (Kompassmuster auf der Einheitssphäre) zu der Ebene, die den MAXIMALEN Punktabstand
    /// minimiert (Minimax/Chebyshev statt Least-Squares) -- siehe Typ-Doku von
    /// <see cref="TryValidatePlanarity"/> für die Begründung. Für eine feste Normale ist der optimale
    /// Ebenen-Offset trivial der Mittelpunkt zwischen minimaler und maximaler Punktprojektion; nur die
    /// Normalenrichtung selbst muss gesucht werden (2 Freiheitsgrade auf der Sphäre).
    /// </summary>
    private static (Vector256<double> Normal, double D) RefineToMinimaxPlane(
        ReadOnlySpan<Vector256<double>> points, Vector256<double> initialNormal)
    {
        var normal = initialNormal;
        double bestHalfRange = HalfRange(points, normal, out double bestD);
        double step = 0.1;
        for (int iteration = 0; iteration < 40 && step > 1e-7; iteration++)
        {
            var (t1, t2) = OrthogonalBasis(normal);
            bool improved = false;
            foreach (var tangent in stackalloc[] { t1, -t1, t2, -t2 })
            {
                var candidateSum = normal + (tangent * step);
                var candidate = candidateSum / Math.Sqrt(Vector256.Dot(candidateSum, candidateSum));
                double halfRange = HalfRange(points, candidate, out double d);
                if (halfRange < bestHalfRange)
                {
                    bestHalfRange = halfRange;
                    bestD = d;
                    normal = candidate;
                    improved = true;
                }
            }
            if (!improved) step *= 0.5;
        }
        return (normal, bestD);
    }

    private static double HalfRange(
        ReadOnlySpan<Vector256<double>> points, Vector256<double> normal, out double d)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var point in points)
        {
            double projection = Vector256.Dot(normal, point);
            if (projection < min) min = projection;
            if (projection > max) max = projection;
        }
        d = (max + min) / 2;
        return (max - min) / 2;
    }

    private static void DumpPlanarityFailure(
        Surface surface, int surfaceIndex, int ringCount, int posListCount,
        ReadOnlySpan<Vector256<double>> allPoints, Vector256<double> minimaxNormal, double minimaxD,
        double distance, double maxOffset, in Precision precision)
    {
        Console.WriteLine(
            $"[DIAG_PLANARITY] surface={surfaceIndex} gml={surface.GmlId} type={surface.SurfaceType} " +
            $"ringPts={ringCount} posLists={posListCount} pts={allPoints.Length} " +
            $"dist={distance:F6} max={maxOffset:F6}");
        Console.WriteLine(
            $"  minimax n=({minimaxNormal[0]:F6},{minimaxNormal[1]:F6},{minimaxNormal[2]:F6}) d={minimaxD:F6}");

        var candidates = new BitSet(allPoints.Length);
        for (int k = 0; k < allPoints.Length; k++) candidates.Set(k);
        if (PlaneFit.TryVertical(in precision, allPoints, candidates, out var vert))
        {
            double vmax = 0;
            for (int k = 0; k < allPoints.Length; k++)
                vmax = Math.Max(vmax, Math.Abs(vert.DistanceToPoint(allPoints[k])));
            Console.WriteLine(
                $"  TryVertical maxRes={vmax:F6} n=({vert.Normal[0]:F6},{vert.Normal[1]:F6},{vert.Normal[2]:F6}) d={vert.D:F6}");
        }
        else
            Console.WriteLine("  TryVertical: fail");

        if (PlaneFit.TryHorizontal(in precision, allPoints, candidates, out var horiz))
        {
            double hmax = 0;
            for (int k = 0; k < allPoints.Length; k++)
                hmax = Math.Max(hmax, Math.Abs(horiz.DistanceToPoint(allPoints[k])));
            Console.WriteLine($"  TryHorizontal maxRes={hmax:F6} d={horiz.D:F6}");
        }

        if (PlaneFit.TryGeneral(in precision, allPoints, candidates, out var gen))
        {
            double gmax = 0;
            for (int k = 0; k < allPoints.Length; k++)
                gmax = Math.Max(gmax, Math.Abs(gen.DistanceToPoint(allPoints[k])));
            Console.WriteLine(
                $"  TryGeneral maxRes={gmax:F6} n=({gen.Normal[0]:F6},{gen.Normal[1]:F6},{gen.Normal[2]:F6})");
        }

        // Per-point residual vs minimax + Z span / XY footprint.
        double zMin = double.MaxValue, zMax = double.MinValue;
        double xMin = double.MaxValue, xMax = double.MinValue;
        double yMin = double.MaxValue, yMax = double.MinValue;
        for (int k = 0; k < allPoints.Length; k++)
        {
            var p = allPoints[k];
            double r = Math.Abs(Vector256.Dot(minimaxNormal, p) - minimaxD);
            zMin = Math.Min(zMin, p[2]); zMax = Math.Max(zMax, p[2]);
            xMin = Math.Min(xMin, p[0]); xMax = Math.Max(xMax, p[0]);
            yMin = Math.Min(yMin, p[1]); yMax = Math.Max(yMax, p[1]);
            if (r > maxOffset * 0.5 || k < 3 || k >= allPoints.Length - 2)
                Console.WriteLine(
                    $"  p[{k}]=({p[0]:F4},{p[1]:F4},{p[2]:F4}) res={r:F6}");
        }
        Console.WriteLine(
            $"  bbox dx={xMax - xMin:F4} dy={yMax - yMin:F4} dz={zMax - zMin:F4}");

        // Quality repairs hint whether wall-split happened.
        if (surface.Quality.Repairs.Length > 0)
        {
            foreach (var repair in surface.Quality.Repairs)
                Console.WriteLine(
                    $"  repair={repair.Code} " +
                    string.Join(",", repair.Parameters.Select(p => $"{p.Name}={p.Value}")));
        }
    }

    private static (Vector256<double>, Vector256<double>) OrthogonalBasis(Vector256<double> normal)
    {
        var arbitrary = Math.Abs(normal[0]) < 0.9
            ? Vector256.Create(1.0, 0.0, 0.0, 0.0)
            : Vector256.Create(0.0, 1.0, 0.0, 0.0);
        var t1raw = arbitrary - (normal * Vector256.Dot(arbitrary, normal));
        var t1 = t1raw / Math.Sqrt(Vector256.Dot(t1raw, t1raw));
        var t2 = normal.CrossProduct(t1);
        return (t1, t2);
    }

    /// <summary>
    /// Invariante 5: keine Volumenüberlappung zwischen den Solid-Komponenten desselben Eingabe-
    /// BuildingParts (teilen bereits denselben Anchor, siehe <see cref="SurfaceExport"/>). Je Solid
    /// werden Flächenschwerpunkte gebildet (Polygon-Außenringe per Ohrabschneiden trianguliert, Löcher
    /// dabei bewusst ignoriert -- reine Auswahl von Testpunkten, keine Genauigkeitsfrage) und per
    /// Ray-Casting-Parität gegen alle Dreiecke des jeweils anderen Solids getestet. Da alle Koordinaten
    /// nach <see cref="CoordinateRepair"/> exakt auf dem <c>Precision.Decimals</c>-Raster liegen, läuft
    /// der eigentliche Containment-Test (anders als früher) vollständig in exakter <see cref="Int128"/>-
    /// Ganzzahlarithmetik (<see cref="IsStrictlyInside"/>): "nahe Null" gibt es dort nicht mehr, eine
    /// Determinante ist entweder exakt 0 (echte Entartung -- Strahl trifft Kante/Ecke exakt) oder
    /// eindeutig positiv/negativ. Ein Flächenschwerpunkt ist selbst als rationaler Wert (Summe der
    /// Rasterpunkte / Anzahl) exakt dargestellt, keine Rundung. Berührende Solids sind weiterhin
    /// erlaubt (ein Schwerpunkt liegt dabei nie exakt auf der fremden Grenzfläche); nur ein Schwerpunkt
    /// ECHT innerhalb eines fremden Solids gilt als Verstoß.
    /// </summary>
    private static bool TryValidateNoOverlap(
        in Precision precision, BuildingPart[] parts, out HealingFailureReason reason, out int partIndexA, out int partIndexB,
        out QualityIssue? adeIssue)
    {
        reason = HealingFailureReason.None;
        partIndexA = -1;
        partIndexB = -1;
        adeIssue = null;
        if (parts.Length < 2) return true;

        double scale = double.Exp10(precision.Decimals);
        var triangleSets = new List<(VertexKey A, VertexKey B, VertexKey C)>[parts.Length];
        var testPointSets = new List<ExactPoint>[parts.Length];
        var bounds = new Bounds[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            CollectTrianglesAndCentroids(parts[i], scale, out triangleSets[i], out testPointSets[i]);
            bounds[i] = ComputeBounds(triangleSets[i]);
        }

        for (int a = 0; a < parts.Length; a++)
        {
            for (int b = 0; b < parts.Length; b++)
            {
                if (a == b) continue;
                // Guenstiger Vorfilter: bei RÄUMLICH DISJUNKTEN Bounding-Boxen (kein gemeinsamer Punkt,
                // nicht einmal eine Beruehrung) koennen sich die Solids unmoeglich ueberlappen -- der
                // teure exakte Containment-Test (Int128-Ray-Cast je Testpunkt) lohnt sich nur, wenn
                // sich die Boxen zumindest beruehren. Bei mehreren raeumlich getrennten Gebaeudeteilen
                // (der Regelfall, z. B. eine Haeuserzeile) spart das die meisten Paare komplett ein.
                if (!BoundsOverlap(bounds[a], bounds[b])) continue;
                foreach (var testPoint in testPointSets[a])
                {
                    if (IsStrictlyInside(testPoint, triangleSets[b]))
                    {
                        reason = HealingFailureReason.SolidComponentsOverlap;
                        partIndexA = a;
                        partIndexB = b;
                        adeIssue = ClassifyOverlap(
                            in precision, parts[a], parts[b], bounds[a], bounds[b], scale);
                        return false;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>Inklusive AABB-Überlappungstest (Berührung zählt als Überlappung): nur bei einer
    /// Lücke auf mindestens einer Achse können sich die Solids nachweislich nicht berühren.</summary>
    private static bool BoundsOverlap(Bounds a, Bounds b)
        => a.MinX <= b.MaxX && b.MinX <= a.MaxX
            && a.MinY <= b.MaxY && b.MinY <= a.MaxY
            && a.MinZ <= b.MaxZ && b.MinZ <= a.MaxZ;

    /// <summary>
    /// Automatische Musterklassifikation eines Overlap-Fundes als standardisiertes
    /// <see cref="QualityCodes.BuildingPartsOverlap"/>-Issue (val3dity 601). Kriterien:
    /// <c>embedded-appendage</c> = Grundriss von <paramref name="partA"/> vollständig im Grundriss von
    /// <paramref name="partB"/> UND (nahezu) identische Sockelhöhe -- das Schornstein-/Turmmuster, das
    /// perspektivisch durch eine bewusste Solid-Vereinigung heilbar wäre; <c>contained-overlap</c> =
    /// Grundriss enthalten, aber abweichende Sockelhöhe; <c>partial-overlap</c> = alles andere
    /// (z. B. doppelt erfasste Gebäudemasse). Läuft nur im bereits feststehenden Fehlerfall --
    /// keine Kosten auf dem Erfolgspfad.
    /// </summary>
    private static QualityIssue ClassifyOverlap(
        in Precision precision, BuildingPart partA, BuildingPart partB,
        Bounds boundsA, Bounds boundsB, double scale)
    {
        // Containment BEIDSEITIG pruefen: die Richtung des ausloesenden Schwerpunkt-Fundes sagt
        // nichts darueber, WER der eingebettete Teil ist -- beim Schornstein-Muster liegt z. B.
        // typischerweise ein DACH-Schwerpunkt des Traegergebaeudes im Schornstein-Volumen, nicht
        // umgekehrt (der Schornstein ragt ueber das Dach hinaus, seine Flaechenschwerpunkte liegen
        // dadurch AUSSERHALB des Traegers).
        bool aInB = FootprintContained(boundsA, boundsB);
        bool bInA = FootprintContained(boundsB, boundsA);
        BuildingPart? contained = aInB ? partA : bInA ? partB : null;
        var (containedBounds, containerBounds) = aInB ? (boundsA, boundsB) : (boundsB, boundsA);
        double baseHeightDelta = Math.Abs(containedBounds.MinZ - containerBounds.MinZ) / scale;
        string pattern = contained is null
            ? "partial-overlap"
            : baseHeightDelta <= precision.PointThreshold ? "embedded-appendage" : "contained-overlap";
        return new QualityIssue(QualityCodes.BuildingPartsOverlap,
            QualitySeverity.Error, QualityStage.Healing,
            new GeometryTarget(GeometryTargetKind.BuildingPart, PartId(partA)),
            [
                new QualityParameter("pattern", pattern),
                new QualityParameter("otherPart", PartId(partB)),
                new QualityParameter("containedPart", contained is null ? "none" : PartId(contained)),
                new QualityParameter("baseHeightDelta",
                    baseHeightDelta.ToString("0.###", CultureInfo.InvariantCulture)),
            ]);

        static bool FootprintContained(Bounds inner, Bounds outer)
            => inner.MinX >= outer.MinX && inner.MaxX <= outer.MaxX
                && inner.MinY >= outer.MinY && inner.MaxY <= outer.MaxY;
    }

    private static Bounds ComputeBounds(List<(VertexKey A, VertexKey B, VertexKey C)> triangles)
    {
        long minX = long.MaxValue, maxX = long.MinValue;
        long minY = long.MaxValue, maxY = long.MinValue;
        long minZ = long.MaxValue, maxZ = long.MinValue;
        foreach (var (a, b, c) in triangles)
        {
            foreach (var v in (ReadOnlySpan<VertexKey>)[a, b, c])
            {
                minX = Math.Min(minX, v.X); maxX = Math.Max(maxX, v.X);
                minY = Math.Min(minY, v.Y); maxY = Math.Max(maxY, v.Y);
                minZ = Math.Min(minZ, v.Z); maxZ = Math.Max(maxZ, v.Z);
            }
        }
        return (minX, maxX, minY, maxY, minZ, maxZ);
    }

    /// <summary>Ein Testpunkt als exakter rationaler Wert <c>Sum / Denominator</c> (Summe von Rasterpunkten
    /// geteilt durch deren Anzahl) -- keine Division, damit keine Rundung entsteht.</summary>
    private readonly record struct ExactPoint(I128Vec3 Sum, long Denominator);

    private readonly record struct I128Vec3(Int128 X, Int128 Y, Int128 Z)
    {
        public static I128Vec3 From(VertexKey k) => new(k.X, k.Y, k.Z);
        public static I128Vec3 operator -(I128Vec3 a, I128Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static I128Vec3 operator +(I128Vec3 a, I128Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static I128Vec3 operator *(I128Vec3 v, long s) => new(v.X * s, v.Y * s, v.Z * s);
        public static I128Vec3 Cross(I128Vec3 a, I128Vec3 b) => new(
            (a.Y * b.Z) - (a.Z * b.Y),
            (a.Z * b.X) - (a.X * b.Z),
            (a.X * b.Y) - (a.Y * b.X));
        public static Int128 Dot(I128Vec3 a, I128Vec3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);
    }

    private static void CollectTrianglesAndCentroids(
        BuildingPart part,
        double scale,
        out List<(VertexKey A, VertexKey B, VertexKey C)> triangles,
        out List<ExactPoint> testPoints)
    {
        triangles = [];
        testPoints = [];
        var points = part.Points.Span;

        foreach (var (surface, surfaceIdx, geometry, geometryIdx) in SurfaceExtensions.EnumerateSurfacesIdxAndGeometriesIdx(part.Surfaces))
        {
            int globalGeometryIndex = part.SurfaceGeometryIndices[surfaceIdx] + geometryIdx;
            int posListStart = part.GeometryPosListIndices[globalGeometryIndex];
            int posListEnd = part.GeometryPosListIndices[globalGeometryIndex + 1];

            if (geometry.GeometryType == GeometryType.TriangulatedSurface)
            {
                for (int p = posListStart; p < posListEnd; p++)
                {
                    int start = part.PosListPointIndices[p];
                    int end = part.PosListPointIndices[p + 1];
                    if (end - start != 3) continue;
                    var ka = ToKey(points[start], scale);
                    var kb = ToKey(points[start + 1], scale);
                    var kc = ToKey(points[start + 2], scale);
                    triangles.Add((ka, kb, kc));
                    testPoints.Add(new ExactPoint(I128Vec3.From(ka) + I128Vec3.From(kb) + I128Vec3.From(kc), 3));
                }
                continue;
            }

            if (posListEnd <= posListStart) continue;
            // Nur der Außenring (erste PosList der Surface) wird für diesen Test per Ohrabschneiden
            // trianguliert -- Löcher werden bewusst ignoriert (siehe Typ-Doku). Eine naive
            // Fan-Triangulation (Dreiecke von Punkt 0 aus) wurde verworfen, weil sie bei KONKAVEN
            // Grundrissen (z. B. Haupthaus mit angebautem Anbau -- genau der Fall, in dem Invariante 5
            // mehrere Solid-Komponenten prüft) Phantom-Dreiecke außerhalb der echten Fläche erzeugt und
            // dadurch falsch-positive Überlappungen meldet. Die Ohrabschneide-Entscheidungen selbst
            // laufen bewusst weiter in `double` (reine Wahl EINER gültigen Zerlegung, keine
            // Genauigkeitsfrage); erst die resultierenden Dreiecksecken werden auf das exakte Raster
            // zurückgeführt (sie liegen ohnehin exakt darauf, siehe `CoordinateRepair`).
            int ringStart = part.PosListPointIndices[posListStart];
            int ringEnd = part.PosListPointIndices[posListStart + 1];
            int count = ringEnd - ringStart;
            if (count < 3) continue;

            var sum = new I128Vec3(0, 0, 0);
            for (int k = 0; k < count; k++) sum += I128Vec3.From(ToKey(points[ringStart + k], scale));
            testPoints.Add(new ExactPoint(sum, count));
            AddFaceViaEarClipping(points, ringStart, count, scale, triangles);
        }
    }

    /// <summary>
    /// Ohrabschneiden für ein einfaches (auch konkaves) 3D-Polygon: Normale per Newell bestimmen (nur
    /// für die Wahl der 2D-Projektionsachse und Wickelrichtung -- Genauigkeit spielt hier anders als
    /// bei Invariante 3 keine Rolle), auf die dominante Koordinatenebene projizieren (wie
    /// <see cref="VectorExtensions.CalculatePolygonArea"/>) und dort klassisch iterativ Ohren
    /// abschneiden.
    /// </summary>
    private static void AddFaceViaEarClipping(
        ReadOnlySpan<Vector256<double>> points, int start, int count, double scale,
        List<(VertexKey A, VertexKey B, VertexKey C)> triangles)
    {
        if (count == 3)
        {
            triangles.Add((ToKey(points[start], scale), ToKey(points[start + 1], scale), ToKey(points[start + 2], scale)));
            return;
        }

        double nx = 0, ny = 0, nz = 0;
        for (int i = 0; i < count; i++)
        {
            var current = points[start + i];
            var next = points[start + ((i + 1) % count)];
            nx += (current[1] - next[1]) * (current[2] + next[2]);
            ny += (current[2] - next[2]) * (current[0] + next[0]);
            nz += (current[0] - next[0]) * (current[1] + next[1]);
        }
        double ax = Math.Abs(nx), ay = Math.Abs(ny), az = Math.Abs(nz);
        int dropAxis = az >= ax && az >= ay ? 2 : (ay >= ax ? 1 : 0);
        // Vorzeichen-Konvention der Drop-Axis-Projektion: (y,z) fuer +x und (x,y) fuer +z sind
        // RECHTShaendige Rahmen (Ring erscheint CCW), (x,z) fuer +y dagegen ist LINKShaendig --
        // die zyklische CCW-Reihenfolge fuer +y waere (z,x). Deshalb muss die Y-Achse bei POSITIVER
        // Normale gespiegelt werden, nicht bei negativer. Die fruehere Bedingung `ny < 0` war
        // invertiert und liess fuer JEDES y-dominante Polygon jede Ohrsuche fehlschlagen -- die
        // Flaeche wurde dann stillschweigend verworfen und fehlte im Paritaets-Zieldreiecksnetz
        // (gefunden 17. Juli 2026 ueber den achsenparallelen Wuerfel-Unit-Test, siehe DevelopmentLog).
        bool flip = dropAxis == 0 ? nx < 0 : dropAxis == 1 ? ny > 0 : nz < 0;

        Span<double> u = stackalloc double[count];
        Span<double> v = stackalloc double[count];
        for (int i = 0; i < count; i++)
        {
            var p = points[start + i];
            double pu = dropAxis == 0 ? p[1] : p[0];
            double pv = dropAxis == 2 ? p[1] : p[2];
            u[i] = flip ? pv : pu;
            v[i] = flip ? pu : pv;
        }

        var remaining = new List<int>(count);
        for (int i = 0; i < count; i++) remaining.Add(i);

        int guard = (count * count) + 8;
        while (remaining.Count > 3 && guard-- > 0)
        {
            int n = remaining.Count;
            bool clipped = false;
            for (int i = 0; i < n; i++)
            {
                int iPrev = remaining[(i - 1 + n) % n];
                int iCurr = remaining[i];
                int iNext = remaining[(i + 1) % n];
                double cross = ((u[iCurr] - u[iPrev]) * (v[iNext] - v[iPrev]))
                    - ((v[iCurr] - v[iPrev]) * (u[iNext] - u[iPrev]));
                if (cross <= 0) continue; // reflex oder kollinear -- keine gueltige Ohrspitze.

                bool anyInside = false;
                for (int k = 0; k < n; k++)
                {
                    int candidate = remaining[k];
                    if (candidate == iPrev || candidate == iCurr || candidate == iNext) continue;
                    if (PointInTriangle2D(u[candidate], v[candidate],
                        u[iPrev], v[iPrev], u[iCurr], v[iCurr], u[iNext], v[iNext]))
                    {
                        anyInside = true;
                        break;
                    }
                }
                if (anyInside) continue;

                triangles.Add((
                    ToKey(points[start + iPrev], scale), ToKey(points[start + iCurr], scale), ToKey(points[start + iNext], scale)));
                remaining.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped)
            {
                // Numerisch entartet: das Restpolygon NICHT stillschweigend verwerfen, sondern als
                // Faecher triangulieren. Ein lokal leicht falsches Dreieck ist fuer den
                // Paritaets-Test weit weniger schaedlich als eine LUECKE im Zieldreiecksnetz --
                // eine fehlende Flaeche verfaelscht die Kreuzungsparitaet JEDES durchlaufenden
                // Strahls. Dieser Zweig ist ein reines Sicherheitsnetz.
                for (int i = 1; i + 1 < remaining.Count; i++)
                    triangles.Add((
                        ToKey(points[start + remaining[0]], scale),
                        ToKey(points[start + remaining[i]], scale),
                        ToKey(points[start + remaining[i + 1]], scale)));
                return;
            }
        }
        if (remaining.Count == 3)
            triangles.Add((
                ToKey(points[start + remaining[0]], scale), ToKey(points[start + remaining[1]], scale), ToKey(points[start + remaining[2]], scale)));
    }

    private static bool PointInTriangle2D(
        double px, double py, double ax, double ay, double bx, double by, double cx, double cy)
    {
        double d1 = Sign(px, py, ax, ay, bx, by);
        double d2 = Sign(px, py, bx, by, cx, cy);
        double d3 = Sign(px, py, cx, cy, ax, ay);
        bool hasNeg = d1 < 0 || d2 < 0 || d3 < 0;
        bool hasPos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNeg && hasPos);

        static double Sign(double px, double py, double ax, double ay, double bx, double by)
            => ((px - bx) * (ay - by)) - ((ax - bx) * (py - by));
    }

    /// <summary>
    /// Acht fest verdrahtete, unterschiedliche ganzzahlige Strahlrichtungen für
    /// <see cref="IsStrictlyInside"/> -- keine Achsenausrichtung, um exakte Kanten-/Eckentartungen bei
    /// den in LOD2-Daten häufigen achsen-/ebenenparallelen Flächen möglichst zu vermeiden. Da die
    /// Prüfung exakt ist, dient die Liste nicht als Mehrheits-/Konsensvotum, sondern als
    /// Fallback-Kette: die erste Richtung, die für KEIN Dreieck exakt entartet (Strahl trifft Kante
    /// oder Ecke exakt, oder Testpunkt liegt exakt in der Dreiecksebene), liefert das Ergebnis.
    /// </summary>
    private static readonly (long X, long Y, long Z)[] ContainmentRayDirections =
    [
        (1, 1, 1),
        (1, -1, 2),
        (-2, 1, 1),
        (3, -5, 7),
        (-7, 4, -9),
        (5, 6, -11),
        (13, -17, 19),
        (-23, 29, 31),
    ];

    /// <summary>
    /// Exakter Containment-Test: alle Koordinaten (Dreiecksecken UND der rationale Testpunkt
    /// <c>Sum / Denominator</c>) sind ganzzahlig bzw. exakte Brüche über gemeinsamen Nenner, daher ist
    /// jede Orientierungs-Determinante entweder exakt 0 (echte Entartung) oder eindeutig positiv/negativ
    /// -- anders als mit `double` gibt es kein "nahe Null"-Rauschen mehr, das eine Berührung von einer
    /// echten Überlappung numerisch ununterscheidbar machen könnte. Pro Dreieck wird geprüft, ob der
    /// UNENDLICHE Strahl (Ursprung Testpunkt, Richtung <c>direction</c>) die Dreiecksebene VORWÄRTS
    /// (t>0) innerhalb des Dreiecks schneidet, per Vorzeichen von vier Determinanten (Orientierung des
    /// Testpunkts zur Ebene, Vorwärtsrichtung über das Vorzeichen von <c>Normal·Richtung</c>, und drei
    /// Kantentests) -- äquivalent zum klassischen Signed-Volume-Segment-Dreieck-Test, aber ohne je einen
    /// konkreten "weit entfernten" zweiten Punkt zu benötigen (der bei sehr großen Gebäuden zu
    /// Ganzzahlüberlauf führen könnte): die Herleitung zeigt, dass sowohl die drei Kantentests als auch
    /// der Vorwärtstest allein aus <c>direction</c>, dem Dreieck und dem Testpunkt-Bruch folgen, ohne
    /// einen zusätzlichen Skalierungsfaktor.
    /// </summary>
    private static bool IsStrictlyInside(
        ExactPoint point, List<(VertexKey A, VertexKey B, VertexKey C)> triangles)
    {
        var sumP = point.Sum;
        long denom = point.Denominator;

        foreach (var (dx, dy, dz) in ContainmentRayDirections)
        {
            var direction = new I128Vec3(dx, dy, dz);
            int crossings = 0;
            bool degenerate = false;

            foreach (var (a, b, c) in triangles)
            {
                var va = I128Vec3.From(a);
                var vb = I128Vec3.From(b);
                var vc = I128Vec3.From(c);
                var edge1 = vb - va;
                var edge2 = vc - va;

                var normal = I128Vec3.Cross(edge1, edge2);
                Int128 normalDotDirection = I128Vec3.Dot(normal, direction);
                if (normalDotDirection == 0) continue; // Strahl parallel zur Dreiecksebene -- kein Schnitt.

                // sign(spDet) == sign(Orient3D(a, b, c, point)) -- p als (Sum - denom*a)/denom eingesetzt,
                // der positive Nenner denom^2 wird beim Vorzeichenvergleich weggekürzt.
                Int128 spDet = Determinant(edge1, edge2, sumP - (va * denom));
                if (spDet == 0) { degenerate = true; break; } // Testpunkt liegt exakt in der Ebene.

                int sp = SignOf(spDet);
                int sNormalDirection = SignOf(normalDotDirection);
                if (sp == sNormalDirection) continue; // Schnitt läge bei t<0, also hinter dem Strahlursprung.

                Int128 s1 = Determinant(direction, (va * denom) - sumP, (vb * denom) - sumP);
                Int128 s2 = Determinant(direction, (vb * denom) - sumP, (vc * denom) - sumP);
                Int128 s3 = Determinant(direction, (vc * denom) - sumP, (va * denom) - sumP);
                if (s1 == 0 || s2 == 0 || s3 == 0) { degenerate = true; break; } // Strahl trifft Kante/Ecke exakt.

                if (SignOf(s1) == SignOf(s2) && SignOf(s2) == SignOf(s3)) crossings++;
            }

            if (degenerate) continue; // diese Richtung ist für diesen Punkt entartet -- naechste versuchen.
            return (crossings % 2) != 0;
        }

        // Alle acht Kandidatenrichtungen exakt entartet -- praktisch nie erwartet (würde erfordern, dass
        // der Testpunkt bzw. der Strahl für ALLE acht Richtungen gleichzeitig exakt auf einer fremden
        // Kante/Ebene liegt). Konservativ als "nicht innen" werten, statt einen Fehlalarm zu riskieren.
        return false;
    }

    private static int SignOf(Int128 v) => v > 0 ? 1 : v < 0 ? -1 : 0;

    /// <summary>Skalares Dreifachprodukt <c>row1 · (row2 × row3)</c>, d. h. die 3x3-Determinante mit den
    /// drei Vektoren als Zeilen.</summary>
    private static Int128 Determinant(I128Vec3 row1, I128Vec3 row2, I128Vec3 row3) =>
        (row1.X * ((row2.Y * row3.Z) - (row2.Z * row3.Y)))
        - (row1.Y * ((row2.X * row3.Z) - (row2.Z * row3.X)))
        + (row1.Z * ((row2.X * row3.Y) - (row2.Y * row3.X)));
}

using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Export;

/// <summary>
/// DEBUG-only Nachprüfung der Solid-Validierungs-Invarianten (CLAUDE.md) auf dem tatsächlich
/// EXPORTIERTEN <see cref="BuildingPart"/>-Ergebnis -- unabhängig vom internen <c>SolidMesh</c>-Zustand,
/// damit auch Export-eigene Fehler (Ring-Sammlung, Loch-Zuordnung, Dreiecks-Export) erfasst werden.
/// Prüft: (1) water-tight, (2) konsistente Außenorientierung, (3) Planarität der Polygon-Surfaces,
/// (5) keine Volumenüberlappung zwischen den Solid-Komponenten desselben Eingabe-BuildingParts
/// (Invariante 4 ist bereits durch <see cref="SurfaceExport"/> selbst erzwungen).
/// </summary>
internal static class SolidValidation
{
    internal readonly record struct SolidValidationFailure(
        string Reason, int PartIndex = -1, int SurfaceIndex = -1, int OtherPartIndex = -1);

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
            if (!TryValidateWatertightAndOrientation(in precision, parts[partIndex], out string wtReason))
            {
                failure = new(wtReason, partIndex);
                return false;
            }
            if (!TryValidatePlanarity(in precision, parts[partIndex], out string planarReason, out int surfaceIndex))
            {
                failure = new(planarReason, partIndex, surfaceIndex);
                return false;
            }
        }
        if (!TryValidateNoOverlap(in precision, parts, out string overlapReason, out int a, out int b))
        {
            failure = new(overlapReason, a, OtherPartIndex: b);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Invariante 1 + 2 aus EINEM gemeinsamen gerichteten Kantendurchlauf: jede ungeordnete Kante
    /// (Polygon-Ringkante ODER Dreieckskante einer TriangulatedSurface) muss GENAU zwei gerichtete
    /// Vorkommen haben, je eines in jede Richtung -- sonst offener Rand/nicht-mannigfaltig (1) oder
    /// widersprüchliche Orientierung (2).
    /// </summary>
    private static bool TryValidateWatertightAndOrientation(
        in Precision precision, BuildingPart part, out string reason)
    {
        reason = string.Empty;
        double scale = double.Exp10(precision.Decimals);
        var edges = new Dictionary<(VertexKey, VertexKey), (int Forward, int Backward)>();
        var points = part.Points.Span;

        for (int surfaceIndex = 0; surfaceIndex < part.Surfaces.Length; surfaceIndex++)
        {
            int posListStart = part.SurfacePosListIndices[surfaceIndex];
            int posListEnd = part.SurfacePosListIndices[surfaceIndex + 1];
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

        foreach (var counts in edges.Values)
        {
            if (counts.Forward + counts.Backward != 2)
            {
                reason = "solid-not-watertight";
                return false;
            }
            if (counts.Forward != 1 || counts.Backward != 1)
            {
                reason = "solid-orientation-conflict";
                return false;
            }
        }
        return true;
    }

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
    /// <c>sqrt(3)/2 * Precision.DecimalsThreshold</c> von IRGENDEINER Ebene, siehe CLAUDE.md).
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
        in Precision precision, BuildingPart part, out string reason, out int surfaceIndex)
    {
        reason = string.Empty;
        surfaceIndex = -1;
        double maxOffset = Math.Sqrt(3) / 2 * precision.DecimalsThreshold;
        var points = part.Points.Span;

        for (int i = 0; i < part.Surfaces.Length; i++)
        {
            var surface = part.Surfaces[i];
            if (surface.Geometry.GeometryType != GeometryType.Polygon) continue;

            int posListStart = part.SurfacePosListIndices[i];
            int posListEnd = part.SurfacePosListIndices[i + 1];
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
                continue; // vollstaendig entartet, andere Pruefungen greifen.

            int pointEnd = part.PosListPointIndices[posListEnd];
            var allPoints = points[ringStart..pointEnd];
            var (normal, d) = RefineToMinimaxPlane(allPoints, plane.Normal);

            for (int p = ringStart; p < pointEnd; p++)
            {
                double distance = Math.Abs(Vector256.Dot(normal, points[p]) - d);
                if (distance > maxOffset)
                {
                    reason = "solid-surface-not-planar";
                    surfaceIndex = i;
                    return false;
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
    /// BuildingParts (teilen bereits denselben Anchor, siehe <see cref="SurfaceExport"/>). Heuristischer
    /// Test (kein exakter CSG-Beweis, siehe Plan-Dokumentation): je Solid werden Flächenschwerpunkte
    /// gebildet (Polygon-Außenringe per Ohrabschneiden trianguliert, Löcher dabei bewusst ignoriert) und per
    /// Ray-Casting-Parität gegen alle Dreiecke des jeweils anderen Solids getestet. Berührende
    /// Solids sind erlaubt (Schwerpunkte liegen dabei nie exakt auf der Nachbarfläche); nur ein
    /// Schwerpunkt ECHT innerhalb eines fremden Solids gilt als Verstoß.
    /// </summary>
    private static bool TryValidateNoOverlap(
        in Precision precision, BuildingPart[] parts, out string reason, out int partIndexA, out int partIndexB)
    {
        reason = string.Empty;
        partIndexA = -1;
        partIndexB = -1;
        if (parts.Length < 2) return true;

        var triangleSets = new List<(Vector256<double> A, Vector256<double> B, Vector256<double> C)>[parts.Length];
        var centroidSets = new List<Vector256<double>>[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            CollectTrianglesAndCentroids(parts[i], out triangleSets[i], out centroidSets[i]);

        double tolerance = precision.DecimalsThreshold;

        for (int a = 0; a < parts.Length; a++)
        {
            for (int b = 0; b < parts.Length; b++)
            {
                if (a == b) continue;
                foreach (var centroid in centroidSets[a])
                {
                    if (IsStrictlyInside(centroid, triangleSets[b], tolerance))
                    {
                        reason = "solid-components-overlap";
                        partIndexA = a;
                        partIndexB = b;
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private static void CollectTrianglesAndCentroids(
        BuildingPart part,
        out List<(Vector256<double> A, Vector256<double> B, Vector256<double> C)> triangles,
        out List<Vector256<double>> centroids)
    {
        triangles = [];
        centroids = [];
        var points = part.Points.Span;

        for (int i = 0; i < part.Surfaces.Length; i++)
        {
            var surface = part.Surfaces[i];
            int posListStart = part.SurfacePosListIndices[i];
            int posListEnd = part.SurfacePosListIndices[i + 1];

            if (surface.Geometry.GeometryType == GeometryType.TriangulatedSurface)
            {
                for (int p = posListStart; p < posListEnd; p++)
                {
                    int start = part.PosListPointIndices[p];
                    int end = part.PosListPointIndices[p + 1];
                    if (end - start != 3) continue;
                    var a = points[start]; var b = points[start + 1]; var c = points[start + 2];
                    triangles.Add((a, b, c));
                    centroids.Add((a + b + c) / 3.0);
                }
                continue;
            }

            if (posListEnd <= posListStart) continue;
            // Nur der Außenring (erste PosList der Surface) wird für diesen heuristischen Test per
            // Ohrabschneiden trianguliert -- Löcher werden bewusst ignoriert (siehe Typ-Doku). Eine
            // naive Fan-Triangulation (Dreiecke von Punkt 0 aus) wurde verworfen, weil sie bei
            // KONKAVEN Grundrissen (z. B. Haupthaus mit angebautem Anbau -- genau der Fall, in dem
            // Invariante 5 mehrere Solid-Komponenten prüft) Phantom-Dreiecke außerhalb der echten
            // Fläche erzeugt und dadurch falsch-positive Überlappungen meldet.
            int ringStart = part.PosListPointIndices[posListStart];
            int ringEnd = part.PosListPointIndices[posListStart + 1];
            int count = ringEnd - ringStart;
            if (count < 3) continue;

            var centroidSum = Vector256<double>.Zero;
            for (int k = 0; k < count; k++) centroidSum += points[ringStart + k];
            centroids.Add(centroidSum / count);
            AddFaceViaEarClipping(points, ringStart, count, triangles);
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
        ReadOnlySpan<Vector256<double>> points, int start, int count,
        List<(Vector256<double> A, Vector256<double> B, Vector256<double> C)> triangles)
    {
        if (count == 3)
        {
            triangles.Add((points[start], points[start + 1], points[start + 2]));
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
        bool flip = dropAxis == 0 ? nx < 0 : dropAxis == 1 ? ny < 0 : nz < 0;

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

                triangles.Add((points[start + iPrev], points[start + iCurr], points[start + iNext]));
                remaining.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped) break; // numerisch entartet -- verbleibendes Restpolygon wird verworfen.
        }
        if (remaining.Count == 3)
            triangles.Add((points[start + remaining[0]], points[start + remaining[1]], points[start + remaining[2]]));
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
    /// Fünf fest verdrahtete, möglichst unterschiedliche Strahlrichtungen für <see cref="IsStrictlyInside"/>
    /// -- keine Achsenausrichtung, um Kanten-/Eckfälle des Zieldreiecksnetzes zu vermeiden.
    /// </summary>
    private static readonly Vector256<double>[] ContainmentRayDirections =
    [
        Normalize(Vector256.Create(1.0, 1.0, 1.0, 0.0)),
        Normalize(Vector256.Create(1.0, -1.0, 1.0, 0.0)),
        Normalize(Vector256.Create(-1.0, 1.0, -1.0, 0.0)),
        Normalize(Vector256.Create(0.123, 0.877, 0.456, 0.0)),
        Normalize(Vector256.Create(-0.552, 0.201, 0.809, 0.0)),
    ];

    private static Vector256<double> Normalize(Vector256<double> v) => v / Math.Sqrt(Vector256.Dot(v, v));

    /// <summary>
    /// Ein einzelner Ray-Cast ist an Kanten/Ecken des Ziel-Dreiecksnetzes numerisch instabil --
    /// gerade bei sich BERÜHRENDEN (nicht überlappenden) Solids liegt ein Flächenschwerpunkt oft nahe
    /// genug an der fremden Grenzfläche, dass bereits eine einzelne Strahlrichtung eine inkonsistente
    /// Parität liefern kann (empirisch an TestKlein-Mehrfach-Solid-Fällen beobachtet: 3 von 5 Richtungen
    /// "innen", 2 von 5 "außen" für einen tatsächlich nur berührenden Fall). Deshalb gilt ein Punkt nur
    /// dann als ECHT innerhalb, wenn ALLE Richtungen aus <see cref="ContainmentRayDirections"/>
    /// übereinstimmend eine ungerade Kreuzungszahl liefern.
    /// </summary>
    private static bool IsStrictlyInside(
        Vector256<double> point,
        List<(Vector256<double> A, Vector256<double> B, Vector256<double> C)> triangles,
        double tolerance)
    {
        foreach (var direction in ContainmentRayDirections)
        {
            int crossings = 0;
            foreach (var (a, b, c) in triangles)
                if (RayIntersectsTriangle(point, direction, a, b, c, out double t) && t > tolerance)
                    crossings++;
            if ((crossings % 2) == 0) return false;
        }
        return true;
    }

    /// <summary>Möller–Trumbore-Schnitttest, ohne Kulling (beide Dreiecksseiten zählen als Treffer).</summary>
    private static bool RayIntersectsTriangle(
        Vector256<double> origin, Vector256<double> direction,
        Vector256<double> a, Vector256<double> b, Vector256<double> c, out double t)
    {
        t = 0;
        var edge1 = b - a;
        var edge2 = c - a;
        var h = direction.CrossProduct(edge2);
        double det = Vector256.Dot(edge1, h);
        if (Math.Abs(det) < 1e-12) return false;
        double invDet = 1.0 / det;
        var s = origin - a;
        double u = invDet * Vector256.Dot(s, h);
        if (u < 0 || u > 1) return false;
        var q = s.CrossProduct(edge1);
        double v = invDet * Vector256.Dot(direction, q);
        if (v < 0 || u + v > 1) return false;
        t = invDet * Vector256.Dot(edge2, q);
        return true;
    }
}

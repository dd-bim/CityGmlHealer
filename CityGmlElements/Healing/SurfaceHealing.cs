using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane2;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGmlElements.Healing;

/// <summary>
/// Erster, flächen-eigener Heilungsschritt -- läuft VOR jeder solid-weiten Verarbeitung
/// (<c>CityGmlHealer.Healing.Dedup</c>), rein lokal auf einer einzelnen <see cref="Surface"/>. Nutzer-
/// Idee: bevor Punkte global über Flächengrenzen hinweg dedupliziert werden, soll jede Fläche zuerst
/// für sich selbst "sauber" gemacht werden -- eine grob gefittete Ebene bestimmen, aufeinanderfolgende
/// (fast) identische Ringpunkte zu einem gemittelten 3D-Punkt zusammenlegen, aus den bereinigten
/// Punkten die Ebene NEU fitten und alle Punkte exakt auf diese Ebene projizieren ("snappen"). Das
/// reduziert Digitalisierungsrauschen genau dort, wo es entsteht (innerhalb einer Fläche), bevor es als
/// scheinbare Mehrdeutigkeit (Non-Manifold-Kanten, fehlgeschlagenes globales Ebenen-Fitting) im
/// solid-weiten Netz auftaucht.
///
/// Bewusst NICHT automatisch beim Einlesen (<c>ReadCityGml</c>) angewendet, sondern ein expliziter,
/// separat aufrufbarer Schritt -- <c>Surface</c>/<c>Polygon</c>/<c>LinearRing</c> selbst bleiben
/// unverändert, es entstehen neue Instanzen (Records).
/// </summary>
public static class SurfaceHealing
{
    /// <summary>
    /// Alle Punkte werden intern relativ zu <paramref name="anchor"/> gerechnet (siehe
    /// <c>SolidMesh.Anchor</c>-Doku für die Begründung: rohe UTM-Koordinaten führen bei der
    /// Kovarianzberechnung im Ebenen-Fitting zu katastrophischer Auslöschung) -- die zurückgegebene
    /// <paramref name="healedSurface"/> enthält daher bereits ANKER-RELATIVE Punkte, keine rohen.
    /// </summary>
    public static bool TryHealSurface(
        in Precision precision,
        Surface surface,
        in Vector256<double> anchor,
        out Surface healedSurface)
    {
        healedSurface = surface;

        // Nur "gesunde" Ringe (kein Parse-/Struktur-Fehler, >=3 Punkte) fliessen ins Fitting/Dedup --
        // ein einzelner kaputter Ring (z. B. LinearRingErrors.InvalidPosList, Points=[]) darf die
        // anderen Ringe DERSELBEN Flaeche nicht blockieren, genau wie vor diesem Schritt.
        bool IsHealable(LinearRing r) => r.LinearRingErrors == LinearRingError.None && r.Points.Length >= 3;

        int healableCount = 0;
        foreach (var poly in surface.Polygons)
            foreach (var ring in poly.LinearRings)
                if (IsHealable(ring)) healableCount++;
        if (healableCount == 0)
            return false;

        // 1. Grobe Anfangsebene aus den rohen (nur verankerten) Punkten aller gesunden Ringe zusammen.
        var raw = new List<Vector256<double>>();
        foreach (var poly in surface.Polygons)
            foreach (var ring in poly.LinearRings)
                if (IsHealable(ring))
                    foreach (var p in ring.Points)
                        raw.Add(p - anchor);

        if (!TryFitPlane(surface.SurfaceType, in precision, raw, out var initialPlane))
            return false;

        // 2. Je gesundem Ring: aufeinanderfolgende (fast) identische Punkte zu einem gemittelten
        // 3D-Punkt zusammenlegen (2D-Distanz in der Anfangsebene als Kriterium, siehe Nutzer-Vorgabe:
        // nur Ring-Nachbarschaft betrachten, keine flaechenweite Allpaar-Pruefung).
        var cleanedRings = new Dictionary<LinearRing, Vector256<double>[]>(healableCount);
        bool anyChanged = false;
        int rawOffset = 0;
        foreach (var poly in surface.Polygons)
        {
            foreach (var ring in poly.LinearRings)
            {
                if (!IsHealable(ring))
                    continue;

                var ringRaw = raw.GetRange(rawOffset, ring.Points.Length);
                rawOffset += ring.Points.Length;

                if (!TryDedupRingConsecutive(in precision, ringRaw, initialPlane, out var cleaned, out bool changed))
                    continue; // dieser eine Ring entartet beim Bereinigen (<3 Punkte uebrig) -- unveraendert durchreichen, nicht die ganze Flaeche verwerfen
                cleanedRings[ring] = cleaned;
                anyChanged |= changed;
            }
        }
        if (cleanedRings.Count == 0)
            return false;

        // 3. Ebene aus den bereinigten Punkten NEU fitten (stabiler als die Anfangsebene, jetzt ohne
        // Digitalisierungsrauschen durch Fast-Duplikate).
        var allCleaned = new List<Vector256<double>>();
        foreach (var r in cleanedRings.Values)
            allCleaned.AddRange(r);
        if (!TryFitPlane(surface.SurfaceType, in precision, allCleaned, out var finalPlane))
            return false;

        // 4. Bereinigte Ringe exakt auf die finale Ebene projizieren ("snappen"), entartete/kaputte
        // Ringe unveraendert durchreichen, neue Records aufbauen.
        var newPolygons = new Polygon[surface.Polygons.Length];
        for (int pi = 0; pi < surface.Polygons.Length; pi++)
        {
            var poly = surface.Polygons[pi];
            var newRings = new LinearRing[poly.LinearRings.Length];
            for (int k = 0; k < poly.LinearRings.Length; k++)
            {
                var oldRing = poly.LinearRings[k];
                if (!cleanedRings.TryGetValue(oldRing, out var cleaned))
                {
                    newRings[k] = oldRing;
                    continue;
                }

                var snapped = new Vector256<double>[cleaned.Length];
                for (int i = 0; i < cleaned.Length; i++)
                    snapped[i] = finalPlane.ProjectToPlane(cleaned[i], out _);

                var corr = oldRing.LinearRingCorrections | LinearRingCorrection.NotPlanarPointsCorrected;
                if (anyChanged)
                    corr |= LinearRingCorrection.DuplicateConsecutivePoints | LinearRingCorrection.CoordinatesChanged;
                newRings[k] = oldRing with { Points = snapped, LinearRingCorrections = corr };
            }
            newPolygons[pi] = poly with { LinearRings = newRings };
        }

        var surfaceCorrections = surface.SurfaceCorrections
            | SurfaceCorrection.GeometryChanged
            | SurfaceCorrection.NotPlanarPointsCorrected;
        healedSurface = surface with { Polygons = newPolygons, SurfaceCorrections = surfaceCorrections };
        return true;
    }

    private static bool TryFitPlane(SurfaceType surfaceType, in Precision precision, List<Vector256<double>> points, out Plane plane)
    {
        var span = CollectionsMarshal.AsSpan(points);
        var candidates = new BitSet();
        for (int i = 0; i < points.Count; i++)
            candidates.Add(i);

        var kind = surfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General,
        };

        return kind switch
        {
            PlaneKind.Horizontal => PlaneFit.TryHorizontal(in precision, span, candidates, out plane, out _, out _),
            PlaneKind.Vertical => PlaneFit.TryVertical(in precision, span, candidates, out plane, out _, out _),
            _ => PlaneFit.TryGeneral(in precision, span, candidates, out plane, out _, out _),
        };
    }

    /// <summary>
    /// Läuft den (zyklischen) Ring ab und legt LAUFE aufeinanderfolgender Punkte, die jeweils
    /// PAARWEISE (Kette, nicht alle gegen den ersten) innerhalb der Punktschwelle (2D, in
    /// <paramref name="plane"/>-Lokalkoordinaten) liegen, zu einem gemittelten 3D-Punkt zusammen.
    /// </summary>
    private static bool TryDedupRingConsecutive(
        in Precision precision,
        List<Vector256<double>> points,
        Plane plane,
        out Vector256<double>[] cleaned,
        out bool changed)
    {
        changed = false;
        int n = points.Count;
        if (n < 3)
        {
            cleaned = [];
            return false;
        }

        double thresholdSq = precision.PointThresholdSquared;
        var locals = new Vector128<double>[n];
        for (int i = 0; i < n; i++)
            locals[i] = plane.ProjectToLocal(points[i]);

        // Startpunkt: irgendeine Position, an der KEIN Zusammenlegen mit dem Vorgänger stattfinden
        // würde -- vermeidet, eine zusammenhängende Laufkette künstlich an der Ring-Naht 0/n-1 zu
        // zerschneiden. Existiert kein solcher Punkt (ALLE Punkte liegen innerhalb der Schwelle), ist
        // der ganze Ring auf einen Punkt entartet -- Abbruch.
        int start = -1;
        for (int i = 0; i < n; i++)
        {
            var d = locals[i] - locals[(i - 1 + n) % n];
            if (Vector128.Dot(d, d) > thresholdSq) { start = i; break; }
        }
        if (start < 0)
        {
            cleaned = [];
            return false;
        }

        var result = new List<Vector256<double>>(n);
        int idx = start;
        for (int count = 0; count < n;)
        {
            var groupSum = points[idx];
            var lastLocal = locals[idx];
            int runLen = 1;
            int next = (idx + 1) % n;
            while (count + runLen < n)
            {
                var d = locals[next] - lastLocal;
                if (Vector128.Dot(d, d) > thresholdSq)
                    break;
                groupSum += points[next];
                lastLocal = locals[next];
                runLen++;
                next = (next + 1) % n;
            }
            result.Add(runLen == 1 ? points[idx] : groupSum / runLen);
            if (runLen > 1)
                changed = true;
            count += runLen;
            idx = next;
        }

        if (result.Count < 3)
        {
            cleaned = [];
            return false;
        }
        cleaned = [.. result];
        return true;
    }
}

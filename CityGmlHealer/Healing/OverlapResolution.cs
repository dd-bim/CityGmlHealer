using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 3b, direkt nach <see cref="Stitching"/>: behandelt Blöcke, die nach dem normalen Stitching
/// KEINE einzige Verbindung zum Rest des Solids gefunden haben (<c>isolatedBlocks</c>). Nutzer-
/// Diagnose: typischer Fall ist eine Gaube/ein Schornstein, dessen Deckfläche als eigene, redundante
/// Fläche exakt koplanar auf einer anderen (z. B. der Dachfläche) liegt, statt korrekt als Loch aus ihr
/// ausgeschnitten zu sein ("Surface auf einer Surface"). Für diesen Fall: den umschließenden Host
/// finden (koplanar + Gast-Rand liegt vollständig innerhalb des Host-Randes, per Winding Number), den
/// Gast-Rand als zusätzlichen Lochring in den Host übernehmen, Host komplett neu triangulieren, Gast
/// löschen. Der Aufrufer (<see cref="Healer"/>) lässt danach <see cref="Stitching"/> erneut laufen --
/// alles, was vorher schon mit dem Gast oder dem Host verbunden war, findet seinen Partner über die
/// (unveränderten) globalen Vertex-Indizes automatisch wieder.
///
/// Der andere von Nutzer beschriebene Fall (eine offene Öffnung schwebt UNVERBUNDEN über einer Fläche,
/// ohne dass irgendwo eine passende, koplanare Deckfläche existiert -- z. B. ein Schornstein mit
/// Wänden, aber ohne Deckfläche) ist hier bewusst NICHT behandelt (Nutzer-Vorgabe: offen lassen, bis
/// klar ist, ob er in echten Daten vorkommt). Ein isolierter Block, für den kein Host gefunden wird,
/// bleibt unverändert -- seine Randkanten bleiben offen und landen wie bisher bei <see cref="HoleClosing"/>.
/// </summary>
public static class OverlapResolution
{
    public static bool TryStampOverlaps(
        in Precision precision,
        SolidMesh mesh,
        List<int> isolatedBlocks,
        out bool anyChanged)
    {
        anyChanged = false;

        foreach (int guestIndex in isolatedBlocks)
        {
            var guest = mesh.Blocks[guestIndex];
            if (guest.TriangleIndices.Count == 0
                || guest.ExteriorBoundaryRingStarts.Count != 1
                || guest.InteriorBoundaryRingStarts.Count != 0)
                continue; // schon verarbeitet (kann nicht als Host gedient haben) oder eigene Löcher -- TODO, vorerst überspringen.

            if (!Stitching.TryCollectFixedRing(mesh, guest, guest.ExteriorBoundaryRingStarts[0], out var guestRingHe))
                continue;

            var guestRing = new int[guestRingHe.Length];
            for (int i = 0; i < guestRingHe.Length; i++)
                guestRing[i] = mesh.OriginVertex(guestRingHe[i]);

            if (!TryFindHost(in precision, mesh, guest, guestRing, out var host))
                continue;

            // Host-Randringe (alle bisherigen, ueber die fixierten Kanten der noch intakten
            // Triangulation) einsammeln, bevor der Host geloescht wird.
            if (host.ExteriorBoundaryRingStarts.Count != 1)
                continue;

            if (!Stitching.TryCollectFixedRing(mesh, host, host.ExteriorBoundaryRingStarts[0], out var hostOuterHe))
                continue;
            var hostOuter = new int[hostOuterHe.Length];
            for (int i = 0; i < hostOuterHe.Length; i++)
                hostOuter[i] = mesh.OriginVertex(hostOuterHe[i]);

            var hostHoles = new List<VertexRing>(host.InteriorBoundaryRingStarts.Count + 1);
            foreach (int start in host.InteriorBoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, host, start, out var ringHe))
                {
                    hostHoles = null!;
                    break;
                }
                var ring = new int[ringHe.Length];
                for (int i = 0; i < ringHe.Length; i++)
                    ring[i] = mesh.OriginVertex(ringHe[i]);
                hostHoles.Add(CreateRing(mesh, host, ring));
            }
            if (hostHoles is null)
                continue;

            hostHoles.Add(CreateRing(mesh, guest, guestRing));

            // Gast entfernen.
            foreach (int t in guest.TriangleIndices.ToArray())
                mesh.DeleteTriangle(t);
            guest.BoundaryRingStarts.Clear();
            guest.ExteriorBoundaryRingStarts.Clear();
            guest.InteriorBoundaryRingStarts.Clear();

            // Host komplett neu aufbauen (alte Triangulation + Constraints geloescht, neu eingefuegt --
            // reuse der bereits verifizierten SurfaceIngest-Session-Maschinerie statt eigener
            // Innenraum-Klassifikation).
            foreach (int t in host.TriangleIndices.ToArray())
                mesh.DeleteTriangle(t);
            host.BoundaryRingStarts.Clear();
            host.ExteriorBoundaryRingStarts.Clear();
            host.InteriorBoundaryRingStarts.Clear();
            host.Start = mesh.TriangleCount;

            var hostPolygon = new SurfacePolygonData(
                CreateRing(mesh, host, hostOuter), [.. hostHoles]);
            if (!SurfaceIngest.TryIngestOne(
                in precision, mesh, host, new SurfaceRingData(host.Plane, [hostPolygon])))
                return false;
            host.Count = mesh.TriangleCount - host.Start;

            anyChanged = true;
#if DEBUG
            HealerDiagnostics.OverlapsStamped++;
#endif
        }

        return true;
    }

    /// <summary>
    /// Sucht unter allen ANDEREN, nicht-leeren Blöcken denjenigen, dessen Ebene mit <paramref name="guest"/>
    /// (fast) koplanar ist UND dessen Außenrand <paramref name="guestRing"/> vollständig umschließt
    /// (Winding Number im lokalen 2D-System des Kandidaten). Bei mehreren Treffern: der kleinste
    /// umschließende Kandidat (unwahrscheinlicher Fall, aber eindeutig -- vermeidet, versehentlich einen
    /// viel größeren, nur zufällig auch umschließenden Block zu treffen).
    /// </summary>
    private static bool TryFindHost(
        in Precision precision,
        SolidMesh mesh,
        SurfaceBlock guest,
        int[] guestRing,
        out SurfaceBlock host)
    {
        host = null!;
        double bestArea = double.MaxValue;

        foreach (var candidate in mesh.Blocks)
        {
            if (candidate == guest || candidate.TriangleIndices.Count == 0)
                continue;
            if (candidate.ExteriorBoundaryRingStarts.Count == 0)
                continue;

            // Koplanaritaet: Normalen (fast) parallel oder antiparallel, UND die Gast-Randpunkte liegen
            // (fast) auf der Kandidaten-Ebene.
            double normalDot = Math.Abs(candidate.Plane.NormalDot(guest.Plane));
            if (normalDot < 1.0 - 1e-6)
                continue;

            bool allOnPlane = true;
            foreach (int v in guestRing)
            {
                double dist = candidate.Plane.DistanceToPoint(mesh.GetSurfacePoint(guest, v));
                if (dist * dist > precision.PlaneThresholdSquared)
                {
                    allOnPlane = false;
                    break;
                }
            }
            if (!allOnPlane)
                continue;

            if (!Stitching.TryCollectFixedRing(mesh, candidate, candidate.ExteriorBoundaryRingStarts[0], out var outerHe))
                continue;
            var outerRing = new int[outerHe.Length];
            for (int i = 0; i < outerHe.Length; i++)
                outerRing[i] = mesh.OriginVertex(outerHe[i]);

            var outer2d = new Vector128<double>[outerRing.Length];
            for (int i = 0; i < outerRing.Length; i++)
                outer2d[i] = candidate.Plane.ProjectToLocal(mesh.GetSurfacePoint(candidate, outerRing[i]));

            bool allInside = true;
            foreach (int v in guestRing)
            {
                var p = candidate.Plane.ProjectToLocal(mesh.GetSurfacePoint(guest, v));
                if (WindingNumber(outer2d, p) == 0)
                {
                    allInside = false;
                    break;
                }
            }
            if (!allInside)
                continue;

            double area = PolygonArea(outer2d);
            if (area < bestArea)
            {
                bestArea = area;
                host = candidate;
            }
        }

        return host is not null;
    }

    private static VertexRing CreateRing(SolidMesh mesh, SurfaceBlock block, int[] vertices)
    {
        var originals = new int[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
            originals[i] = mesh.GetOriginalPointIndex(block, vertices[i]);
        return new VertexRing(vertices, originals);
    }

    /// <summary>Standard-Winding-Number-Test (Sunday), robust gegenüber achsparallelen Kanten -- 0 heißt außerhalb.</summary>
    private static int WindingNumber(Vector128<double>[] polygon, Vector128<double> p)
    {
        int wn = 0;
        int n = polygon.Length;
        for (int i = 0; i < n; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % n];
            if (a[1] <= p[1])
            {
                if (b[1] > p[1] && Cross(a, b, p) > 0)
                    wn++;
            }
            else
            {
                if (b[1] <= p[1] && Cross(a, b, p) < 0)
                    wn--;
            }
        }
        return wn;
    }

    private static double Cross(Vector128<double> a, Vector128<double> b, Vector128<double> p)
        => ((b[0] - a[0]) * (p[1] - a[1])) - ((p[0] - a[0]) * (b[1] - a[1]));

    private static double PolygonArea(Vector128<double>[] polygon)
    {
        double sum = 0;
        int n = polygon.Length;
        for (int i = 0; i < n; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % n];
            sum += (a[0] * b[1]) - (b[0] * a[1]);
        }
        return Math.Abs(sum) * 0.5;
    }
}

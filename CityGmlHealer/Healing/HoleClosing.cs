using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Grid;
using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 4 (nach Stitching, VOR Merge -- Nutzer-Vorgabe: Merge braucht dann keine Loch-Sonderregeln
/// mehr): jede von <see cref="Stitching"/> übrig gelassene offene Randkante gehört zu einem echten
/// Loch im Solid. Mehrere offene Kanten (ggf. von verschiedenen Flächen) können gemeinsam den Rand
/// EINES Lochs bilden -- <see cref="GroupIntoCycles"/> setzt sie zu geschlossenen Zyklen zusammen.
///
/// Design (Nutzer-Vorgabe): ein Loch wird GENAU WIE eine normale Flächen-Erzeugung behandelt (siehe
/// <see cref="SurfaceIngest"/>) -- die Kette der offenen Randkanten gibt direkt die Polygongrenze vor,
/// ihre (bereits vorhandenen, globalen) Punkte bestimmen die Ebene (<see cref="PlaneKind.General"/>).
/// Lässt sich KEINE gemeinsame Ebene für den ganzen Rand fitten (komplexer, nicht-planarer Defekt --
/// häufig bei größeren fehlenden Bereichen), greift <see cref="TryEarClip"/> (Nutzer-Vorgabe): das
/// Loch wird Ohr-für-Ohr verkleinert, JEDES Ohr wird eine eigene, trivial plane Dreiecksfläche --
/// beim nachfolgenden <see cref="SurfaceMerge"/> sollte der Großteil dieser Splitter-Dreiecke mit
/// ihren jeweiligen Nachbarn wieder zu wenigen echten Flächen verschmelzen.
///
/// Neue Flächen bekommen <see cref="SurfaceType.None"/>: sie dürfen beim Merge mit JEDEM Nachbarn
/// verschmelzen (nicht nur gleichartigen), fallen dabei immer selbst weg und der überlebende Nachbar
/// behält seinen eigenen Typ (Nutzer-Vorgabe, siehe <see cref="SurfaceBlock.SurfaceType"/>-Doku).
///
/// Die neue Fläche muss die Randschleife GEGENÜBER der Reihenfolge traversieren, in der die
/// bestehenden Nachbarn ihre offenen Kanten selbst führen (derselbe "benachbarte Flächen durchlaufen
/// eine gemeinsame Kante entgegengesetzt"-Grundsatz wie beim Stitching) -- deshalb wird der
/// eingesammelte Zyklus vor der Einfügung umgekehrt.
/// </summary>
public static class HoleClosing
{
    public static bool TryCloseRemainingHoles(in Precision precision, SolidMesh mesh, List<int> openHalfEdges)
    {
        if (openHalfEdges.Count == 0)
            return true;

        var allCycles = GroupIntoCycles(mesh, openHalfEdges);
        foreach (var cycle in allCycles)
        {
            if (!TryFillHole(in precision, mesh, cycle))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Gruppiert offene Randkanten zu geschlossenen Zyklen: von <c>Dest(edge)</c> aus wird die
    /// nächste offene Kante mit demselben Ursprung gesucht (Vertex-Kettung, solid-weit über alle
    /// beteiligten Flächen hinweg -- ein Loch kann von mehreren Nachbarflächen gemeinsam umrandet
    /// sein). Liefert je Zyklus die geordnete Liste globaler Vertex-Indizes.
    /// </summary>
    private static List<List<int>> GroupIntoCycles(SolidMesh mesh, List<int> openHalfEdges)
    {
        var byOrigin = new Dictionary<int, List<int>>();
        foreach (int he in openHalfEdges)
        {
            int origin = mesh.OriginVertex(he);
            if (!byOrigin.TryGetValue(origin, out var list))
                byOrigin[origin] = list = [];
            list.Add(he);
        }

        var consumed = new HashSet<int>();
        var cycles = new List<List<int>>();

        foreach (int start in openHalfEdges)
        {
            if (!consumed.Add(start))
                continue;

            var vertices = new List<int> { mesh.OriginVertex(start) };
            int current = start;
            int guard = openHalfEdges.Count + 16;
            while (guard-- > 0)
            {
                int dest = mesh.DestVertex(current);
                if (dest == vertices[0])
                    break; // Zyklus geschlossen

                vertices.Add(dest);

                if (!byOrigin.TryGetValue(dest, out var candidates))
                    return []; // sollte bei einer echten Loch-Randschleife nie passieren

                // An einer Verzweigung (Vertex mit mehreren offenen Kanten, z. B. eine Ecke, an der
                // mehrere Löcher gleichzeitig angrenzen) ist "die erste unverbrauchte" willkürlich und
                // kann faelschlich zwei getrennte Löcher zu einem Riesenzyklus zusammenkleben.
                // Stattdessen: die Fortsetzung waehlen, die am wenigsten "abbiegt" (groesstes
                // Skalarprodukt der Richtung mit der eingehenden Kante).
                var incomingDirRaw = mesh.GetSearchPoint(dest) - mesh.GetSearchPoint(mesh.OriginVertex(current));
                double incomingLen = Math.Sqrt(Vector256.Sum(incomingDirRaw * incomingDirRaw));
                var incomingDir = incomingLen > 1e-12 ? incomingDirRaw / Vector256.Create(incomingLen) : incomingDirRaw;
                int next = -1;
                double bestDot = double.NegativeInfinity;
                foreach (int candidate in candidates)
                {
                    if (consumed.Contains(candidate)) continue;
                    var candidateDirRaw = mesh.GetSearchPoint(mesh.DestVertex(candidate)) - mesh.GetSearchPoint(dest);
                    double candidateLen = Math.Sqrt(Vector256.Sum(candidateDirRaw * candidateDirRaw));
                    var candidateDir = candidateLen > 1e-12 ? candidateDirRaw / Vector256.Create(candidateLen) : candidateDirRaw;
                    double dot = Vector256.Dot(incomingDir, candidateDir);
                    if (next < 0 || dot > bestDot)
                    {
                        bestDot = dot;
                        next = candidate;
                    }
                }
                if (next < 0)
                    return [];

                consumed.Add(next);
                current = next;
            }

            cycles.Add(vertices);
        }

        return cycles;
    }

    /// <summary>
    /// Versucht zuerst EINE gemeinsame Ebene für die ganze Randschleife (Normalfall). Gelingt das
    /// nicht, greift <see cref="TryEarClip"/> (siehe Typ-Doku).
    /// </summary>
    private static bool TryFillHole(in Precision precision, SolidMesh mesh, List<int> cycle)
    {
        if (cycle.Count < 3)
            return false;

        // Traversierungsrichtung umkehren -- siehe Typ-Doku. Gilt für BEIDE Pfade (gemeinsame Ebene
        // UND Ear-Clipping), deshalb hier zentral vor der Verzweigung.
        cycle.Reverse();

        var points3d = new Vector256<double>[cycle.Count];
        for (int i = 0; i < cycle.Count; i++)
            points3d[i] = mesh.GetSearchPoint(cycle[i]);

        var localIndices = new BitSet();
        for (int i = 0; i < cycle.Count; i++) localIndices.Add(i);

        if (PlaneFit.TryGeneral(in precision, points3d.AsSpan(), localIndices, out var plane, new BitSet()))
        {
            bool built = TryBuildSurfaceFromRing(in precision, mesh, cycle, points3d, plane);
#if DEBUG
            if (built) HealerDiagnostics.HolesFilledViaPlane++;
            else HealerDiagnostics.HoleFillFailed++;
#endif
            return built;
        }

        bool earClipped = TryEarClip(in precision, mesh, cycle);
#if DEBUG
        if (earClipped) HealerDiagnostics.HolesFilledViaEarClip++;
        else HealerDiagnostics.HoleFillFailed++;
#endif
        return earClipped;
    }

    /// <summary>
    /// Baut aus einer (bereits Vertex-Zyklus-geordneten, fürs Constrain unangetasteten) Randschleife
    /// eine neue Fläche mit der übergebenen, bereits gefitteten Ebene -- mechanisch identisch zu
    /// <see cref="SurfaceIngest"/>, nur ohne vorgelagerten 3D-Dedup (die Punkte sind bereits global
    /// dedupliziert). Die Einfüge-Reihenfolge fürs Startdreieck wird auf einer eigenen Kopie
    /// vertauscht, damit die Ring-Adjazenz von <paramref name="ring"/> selbst nicht zerstört wird.
    /// </summary>
    private static bool TryBuildSurfaceFromRing(
        in Precision precision, SolidMesh mesh, List<int> ring, Vector256<double>[] points3d, Plane plane)
    {
        var local2d = new Vector128<double>[ring.Count];
        var min = Vector128.Create(double.MaxValue);
        var max = Vector128.Create(double.MinValue);
        for (int i = 0; i < ring.Count; i++)
        {
            var p2d = plane.ProjectToLocal(points3d[i]);
            local2d[i] = p2d;
            min = Vector128.Min(min, p2d);
            max = Vector128.Max(max, p2d);
        }

        if (!FixedGrid.TryDetermine(in precision, min, max, out var grid))
            return false;

        var gridPointOf = new Vector128<long>[ring.Count];
        for (int i = 0; i < ring.Count; i++)
            gridPointOf[i] = grid.ToGrid(local2d[i]);

        // Eigene Kopie fuer die Einfuege-Reihenfolge -- ring selbst (Ring-Adjazenz!) bleibt unangetastet.
        var insertOrder = new List<int>(ring);
        var insertGridPoints = (Vector128<long>[])gridPointOf.Clone();

        int nonCollinear = -1;
        int detSign = 0;
        for (int i = 2; i < insertGridPoints.Length; i++)
        {
            detSign = DeterminantSign(insertGridPoints[0], insertGridPoints[1], insertGridPoints[i]);
            if (detSign != 0) { nonCollinear = i; break; }
        }
        if (nonCollinear < 0)
            return false;

        if (nonCollinear != 2)
        {
            (insertOrder[2], insertOrder[nonCollinear]) = (insertOrder[nonCollinear], insertOrder[2]);
            (insertGridPoints[2], insertGridPoints[nonCollinear]) = (insertGridPoints[nonCollinear], insertGridPoints[2]);
        }
        if (detSign < 0)
        {
            (insertOrder[0], insertOrder[1]) = (insertOrder[1], insertOrder[0]);
            (insertGridPoints[0], insertGridPoints[1]) = (insertGridPoints[1], insertGridPoints[0]);
        }

        var block = new SurfaceBlock
        {
            Index = mesh.Blocks.Count,
            SourceSurfaceIndex = -1,
            SurfaceType = SurfaceType.None,
            Start = mesh.TriangleCount,
            Plane = plane,
        };
        mesh.Blocks.Add(block);

        mesh.BeginInsertionSession(block.Index, plane, grid);
        for (int i = 0; i < ring.Count; i++)
            mesh.RegisterGridPoint(ring[i], gridPointOf[i]);

        mesh.BuildInitialTriangle(insertOrder[0], insertOrder[1], insertOrder[2]);
        for (int i = 3; i < insertOrder.Count; i++)
        {
            if (!mesh.InsertPoint(insertOrder[i]))
                return false;
        }

        // Echte Randschleife (Original-Reihenfolge) als EINEN Ring constrainen -- eine Lochfläche hat
        // nach Definition keine eigenen inneren Löcher.
        int firstFixedHalfEdge = -1;
        for (int i = 0; i < ring.Count; i++)
        {
            int gA = ring[i];
            int gB = ring[(i + 1) % ring.Count];
            if (gA == gB) continue;
            if (!mesh.TryConstrainSegmentSnapped(gA, gB))
                return false;
            if (firstFixedHalfEdge < 0)
                firstFixedHalfEdge = mesh.FindFixedEdge(gA, gB);
        }
        if (firstFixedHalfEdge >= 0)
            block.BoundaryRingStarts.Add(firstFixedHalfEdge);

        block.Count = mesh.TriangleCount - block.Start;
        return true;
    }

    /// <summary>
    /// Fallback für Randschleifen ohne gemeinsame Ebene (Nutzer-Vorgabe): klassisches Ear-Clipping.
    /// Die Ohr-ENTSCHEIDUNG (konvex? kein anderer Randpunkt im Dreieck?) läuft in EINER konsistenten
    /// 2D-Projektion senkrecht zur Newell-Normalen der gesamten (ggf. nicht-planaren) Schleife -- das
    /// ist die einzige Stelle, an der direkt mit rohen 3D-Koordinaten gerechnet wird (Nutzer-Anmerkung),
    /// aber unproblematisch, weil eine Newell-Normale (anders als ein Ebenen-Fit) für JEDE geschlossene
    /// Punktfolge existiert, planar oder nicht. Jedes abgeschnittene Ohr wird einzeln über
    /// <see cref="TryBuildSurfaceFromRing"/> mit den ECHTEN 3D-Koordinaten seiner drei Punkte und einer
    /// dafür frisch (trivial, 3 Punkte fitten immer exakt) gefitteten Ebene eingefügt.
    /// </summary>
    private static bool TryEarClip(in Precision precision, SolidMesh mesh, List<int> cycle)
    {
        if (cycle.Count < 3)
            return false;

        var normal = ComputeNewellNormal(mesh, cycle);
        if (normal is not { } n)
            return false;

        // Beliebige, zu n orthogonale 2D-Basis (axisX = n × Welt-Z, oder Welt-X als Ausweichrichtung
        // falls n fast parallel zu Welt-Z ist).
        var worldZ = Vector256.Create(0.0, 0.0, 1.0, 0.0);
        var axisX = n.CrossProduct(worldZ);
        if (Vector256.Sum(axisX * axisX) < 1e-20)
            axisX = n.CrossProduct(Vector256.Create(1.0, 0.0, 0.0, 0.0));
        axisX /= Math.Sqrt(Vector256.Sum(axisX * axisX));
        var axisY = n.CrossProduct(axisX);

        var remaining = new List<int>(cycle);
        var proj = new List<Vector128<double>>(cycle.Count);
        foreach (int v in cycle)
        {
            var p = mesh.GetSearchPoint(v);
            proj.Add(Vector128.Create(Vector256.Dot(p, axisX), Vector256.Dot(p, axisY)));
        }

        // Polygon in der Projektion auf CCW normieren (Ear-Clipping-Konvention) -- signierte Flaeche
        // per Shoelace-Formel.
        double signedArea = 0;
        for (int i = 0; i < proj.Count; i++)
        {
            var a = proj[i];
            var b = proj[(i + 1) % proj.Count];
            signedArea += (a[0] * b[1]) - (b[0] * a[1]);
        }
        if (signedArea < 0)
        {
            remaining.Reverse();
            proj.Reverse();
        }

        int guard = (cycle.Count * cycle.Count) + 16;
        while (remaining.Count > 3 && guard-- > 0)
        {
            int earIndex = FindEar(proj);
            if (earIndex < 0)
                return false; // keine gueltige Ohr-Konfiguration mehr -- echte Selbstueberschneidung

            int prevIdx = (earIndex - 1 + remaining.Count) % remaining.Count;
            int nextIdx = (earIndex + 1) % remaining.Count;

            if (!TryBuildTriangleSurface(in precision, mesh, remaining[prevIdx], remaining[earIndex], remaining[nextIdx]))
                return false;

            remaining.RemoveAt(earIndex);
            proj.RemoveAt(earIndex);
        }

        return remaining.Count == 3
            && TryBuildTriangleSurface(in precision, mesh, remaining[0], remaining[1], remaining[2]);
    }

    /// <summary>Newell-Normale: liefert für JEDE geschlossene Punktfolge (planar oder nicht) eine sinnvolle Referenzrichtung, im Gegensatz zu einem Ebenen-Fit, der bei zu großer Abweichung scheitert.</summary>
    private static Vector256<double>? ComputeNewellNormal(SolidMesh mesh, List<int> cycle)
    {
        var normal = Vector256<double>.Zero;
        for (int i = 0; i < cycle.Count; i++)
        {
            var p1 = mesh.GetSearchPoint(cycle[i]);
            var p2 = mesh.GetSearchPoint(cycle[(i + 1) % cycle.Count]);
            normal += Vector256.Create(
                (p1[1] - p2[1]) * (p1[2] + p2[2]),
                (p1[2] - p2[2]) * (p1[0] + p2[0]),
                (p1[0] - p2[0]) * (p1[1] + p2[1]),
                0.0);
        }

        double lenSq = Vector256.Sum(normal * normal);
        if (lenSq < 1e-20)
            return null; // vollstaendig entartet (z. B. alle Punkte kollinear)

        return normal / Math.Sqrt(lenSq);
    }

    /// <summary>Sucht ein gültiges Ohr in der 2D-projizierten, CCW-normierten Randschleife: konvex UND kein anderer Randpunkt im Dreieck.</summary>
    private static int FindEar(List<Vector128<double>> proj)
    {
        int n = proj.Count;
        for (int i = 0; i < n; i++)
        {
            var prev = proj[(i - 1 + n) % n];
            var cur = proj[i];
            var next = proj[(i + 1) % n];

            if (Cross2D(cur - prev, next - cur) <= 0)
                continue; // reflex (oder entartet) -- kein Ohr-Kandidat

            bool anyInside = false;
            for (int j = 0; j < n; j++)
            {
                if (j == i || j == (i - 1 + n) % n || j == (i + 1) % n) continue;
                if (PointInTriangle2D(proj[j], prev, cur, next)) { anyInside = true; break; }
            }
            if (!anyInside)
                return i;
        }
        return -1;
    }

    private static double Cross2D(Vector128<double> a, Vector128<double> b) => (a[0] * b[1]) - (a[1] * b[0]);

    private static bool PointInTriangle2D(Vector128<double> p, Vector128<double> a, Vector128<double> b, Vector128<double> c)
    {
        double d1 = Cross2D(b - a, p - a);
        double d2 = Cross2D(c - b, p - b);
        double d3 = Cross2D(a - c, p - c);
        bool hasNeg = d1 < 0 || d2 < 0 || d3 < 0;
        bool hasPos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNeg && hasPos);
    }

    /// <summary>Baut ein einzelnes Ohr-Dreieck als eigene, triviale (immer plane) Fläche.</summary>
    private static bool TryBuildTriangleSurface(in Precision precision, SolidMesh mesh, int a, int b, int c)
    {
        var points3d = new[] { mesh.GetSearchPoint(a), mesh.GetSearchPoint(b), mesh.GetSearchPoint(c) };
        var localIndices = new BitSet();
        localIndices.Add(0); localIndices.Add(1); localIndices.Add(2);

        if (!PlaneFit.TryGeneral(in precision, points3d.AsSpan(), localIndices, out var plane, new BitSet()))
            return false;

        return TryBuildSurfaceFromRing(in precision, mesh, [a, b, c], points3d, plane);
    }
}

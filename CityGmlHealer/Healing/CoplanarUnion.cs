using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Nutzt <see cref="SurfaceMerge"/>s Winding-Vereinigungsprinzip (siehe dort, insbesondere
/// <c>TryBuildUnionSurfaceData</c>: "alle gerichteten Randconstraints gemeinsam in EINE CDT, das
/// Nonzero-Winding-Kriterium löst Überlappungen automatisch auf") für genau EIN Szenario: zwei
/// koplanare Flächen derselben Solid-Komponente, die sich GEOMETRISCH ECHT ÜBERLAPPEN (nicht nur
/// zufällig auf derselben Ebene liegen), aber wegen dieser Überlappung nie ein sauberes, direktes
/// Kantenpaar bilden konnten (<see cref="Stitching.CanPair"/> lehnt Deckungsgleichheit korrekt ab).
///
/// <b>Bewusst eng gefasst (Nutzer-Vorgabe nach DDn-Root-Cause-Analyse):</b> Diese Klasse ist KEIN
/// allgemeines "vereinige alle koplanaren Flächen einer Komponente auf einen Rutsch". Eine frühere,
/// breitere Fassung (alle koplanaren, typkompatiblen Blöcke mit mindestens einer offenen Halbkante
/// wurden zu EINER Gruppe zusammengefasst, unabhängig davon, ob sie sich überhaupt berührten) erwies
/// sich auf vollem DDn als netto schädlich: 454 vormalige Fehlschläge wurden zwar echt behoben, aber
/// 986 vorher erfolgreiche Buildings gingen neu kaputt (netto +532) -- selbst technisch ERFOLGREICHE
/// (verifiziert neu gestitchte) Vereinigungen hinterließen offenbar eine gröbere, für die
/// nachgelagerte <see cref="HoleClosing"/>-Phase schwerer schließbare Restfläche, weil dabei auch
/// völlig unbeteiligte, einander gar nicht überlappende koplanare Flächen (z. B. zwei unabhängige
/// Löcher auf demselben Dach) unnötig mitvereinigt wurden. Jetzige Fassung: <b>ausschließlich
/// paarweise</b> (nie mehr als zwei Flächen auf einmal, kontrollierbarer als eine N-äre Gruppe), und
/// nur wenn <see cref="RingsOverlap"/> eine ECHTE geometrische Überlappung der projizierten
/// Außenränder bestätigt (Kantenkreuzung oder Eckpunkt-Enthaltung, nicht nur gemeinsame Ebene). Die
/// Nonzero-Winding-CDT erhält dabei strukturell die Außengrenze der Vereinigung beider Ränder (jeder
/// Punkt, der in irgendeinem der beiden Original-Ränder lag, bleibt Teil der Union).
///
/// Zusätzlich bewusst konservativer Geltungsbereich (unverändert): greift NUR für Flächen, die
/// aktuell mindestens eine offene Halbkante besitzen -- eine bereits vollständig gepaarte,
/// unauffällige Fläche wird nie angefasst. Das bestehende, bereits an zehntausenden Gebäuden
/// bewährte <see cref="SurfaceMerge"/> (reiner Zwei-Flächen-Fall über eine gemeinsame Kante) bleibt
/// dadurch komplett unverändert und unangetastet -- diese Klasse ergänzt, ersetzt aber nicht.
///
/// <b>Transaktional je Paar, kein Alles-oder-nichts über mehrere Paare:</b> scheitert die Vereinigung
/// eines einzelnen Paares, wird NUR dieses Paar unverändert übersprungen (vollständiger Rollback
/// über <see cref="Mesh.MeshBlockTransaction"/> plus <see cref="RestoreOriginalBlocks"/>) -- seine
/// offenen Kanten bleiben offen und fallen wie ohne
/// diese Klasse an <see cref="HoleClosing"/>/<c>open-boundaries-remain</c>, statt die gesamte
/// Building-Heilung zu verwerfen.
/// </summary>
internal static class CoplanarUnion
{
    internal readonly record struct UnionFailure(HealingFailureReason Reason, BlockId Block = default);

    private const double CoplanarNormalDotThreshold = 1.0 - 1e-6;

    /// <summary>
    /// Nur Blöcke mit mindestens einer offenen Halbkante sind Kandidaten (klein, meist 2-10). Prüft
    /// jedes Kandidatenpaar einzeln (nie mehr als zwei Flächen auf einmal, siehe Klassendoku) und
    /// vereinigt nur Paare mit echter geometrischer Überlappung (<see cref="RingsOverlap"/>) oder
    /// vollständiger Enthaltung (<see cref="IsContainedIn"/>). Liefert <paramref name="changed"/> =
    /// <c>true</c>, wenn mindestens ein Paar ERFOLGREICH verändert wurde (der Aufrufer soll die
    /// äußere Guard-Schleife weiterlaufen lassen) und getrennt davon <paramref name="meshTouched"/> =
    /// <c>true</c>, wenn IRGENDEIN Union-Versuch unternommen wurde -- auch ein am Ende
    /// fehlgeschlagener, sauber zurückgerollter Versuch verschiebt Dreiecks-Slot-Nummern über den
    /// gemeinsamen, mesh-weiten Wiederverwendungs-Pool (siehe <see cref="TryUnionGroup"/>-Kommentar),
    /// wodurch die `openHalfEdges`-Liste des Aufrufers ungültig werden kann, OBWOHL logisch nichts
    /// behoben wurde. Der Aufrufer muss deshalb bei `meshTouched=true` `openHalfEdges` neu abfragen,
    /// unabhängig davon, ob er wegen `changed=false` die Schleife verlässt. Wurde dagegen GAR NICHTS
    /// versucht (keine Kandidatenpaare, oder alle scheiterten schon an Komponenten-/Koplanaritäts-/
    /// Typ-/Überlappungs-Vorprüfung), bleibt `meshTouched=false` und ein erneuter Stitch-Aufruf ist
    /// unnötig (root-cause-relevant: ein unnötiger zweiter <see cref="Stitching.TryStitchAll"/>-Aufruf
    /// auf einem bereits stabilen Mesh erwies sich an einem realen DDn-Gebäude selbst als
    /// verhaltensändernd, siehe doc/DevelopmentLog.md). Kein Fehlschlagpfad mehr: ein einzelnes nicht
    /// behandelbares Paar wird intern übersprungen: die nächste äußere Stitching-Iteration des
    /// Aufrufers erfasst durch dieselbe erneute Kandidatensuche automatisch auch Paare, die erst durch
    /// EIN vorheriges Paar dieses Aufrufs veränderte Ränder bekommen haben (siehe Kommentar an der
    /// äußeren Schleife unten).
    /// </summary>
    internal static void TryUnionOpenBoundaryGroups(
        in Precision precision, SolidMesh mesh, List<HalfEdgeId> openHalfEdges, HealingLog? log,
        out bool changed, out bool meshTouched)
    {
        changed = false;
        meshTouched = false;
        if (openHalfEdges.Count == 0)
            return;

        var candidateBlocks = new SortedSet<int>();
        foreach (var edge in openHalfEdges)
        {
            int blockIndex = mesh.TriSurface[SolidMesh.TriangleOf(edge)];
            if (blockIndex >= 0
                && mesh.Blocks[blockIndex].TriangleIndices.Count > 0
                && mesh.Blocks[blockIndex].ComponentId >= 0)
                candidateBlocks.Add(blockIndex);
        }
        if (candidateBlocks.Count < 2)
            return;

        var candidates = candidateBlocks.ToList();
        for (int ai = 0; ai < candidates.Count; ai++)
        {
            int a = candidates[ai];
            if (mesh.Blocks[a].TriangleIndices.Count == 0)
                continue; // durch ein früheres Paar in diesem Aufruf bereits entfernt/absorbiert.

            for (int bi = ai + 1; bi < candidates.Count; bi++)
            {
                int b = candidates[bi];
                if (mesh.Blocks[b].TriangleIndices.Count == 0)
                    continue;
                var blockA = mesh.Blocks[a];
                var blockB = mesh.Blocks[b];
                if (blockA.ComponentId != blockB.ComponentId)
                    continue;
                if (!IsCoplanar(blockA.Plane, blockB.Plane))
                    continue;
                if (!SurfaceMerge.TypesCompatible(blockA.SurfaceType, blockB.SurfaceType, out _))
                    continue;

                // Vor einer echten Union: ist eine der beiden Flächen geometrisch VOLLSTÄNDIG in der
                // anderen enthalten (redundante Teil-/Duplikat-Fläche, kein echter Ergänzungsfall)?
                // Root-Cause-Analyse an DESNALK0q5003JmO (siehe doc/DevelopmentLog.md): eine echte
                // Winding-Vereinigung würde dabei die JEWEILS EIGENEN, unterschiedlichen Nachbarn
                // beider Flächen auf EINEN gemeinsamen Knoten zwingen -- das kann einen
                // Paritätswiderspruch erzeugen, der vorher gar nicht existierte. Die enthaltene
                // Fläche wird stattdessen wie bei einem exakten Duplikat vollständig entfernt.
                if (!TryRemoveContainedPair(mesh, blockA, blockB, log, out bool removedContained))
                    continue; // Sollte laut Vertrag nie fehlschlagen; defensiv trotzdem überspringen.
                if (removedContained)
                {
                    changed = true;
                    meshTouched = true;
                    break; // 'a' ist verbraucht oder 'b' entfernt -- weiter mit dem nächsten äußeren Kandidaten.
                }

                // Nur bei ECHTER geometrischer Überlappung vereinigen (Nutzer-Vorgabe) -- reine
                // Koplanarität ohne Überlappung (z. B. zwei unabhängige Löcher auf demselben Dach)
                // bleibt unangetastet und fällt wie ohne diese Klasse an HoleClosing.
                if (!RingsOverlap(mesh, blockA, blockB))
                    continue;

                meshTouched = true;
                if (TryUnionGroup(in precision, mesh, [a, b], log, out _))
                {
                    changed = true;
                    break; // Survivor (a ODER b) hat jetzt neue Geometrie -- weiter mit dem nächsten a.
                }
                // Fehlschlag: vollständiger Rollback in TryUnionGroup, beide Flächen unverändert
                // (siehe TryUnionGroup-Kommentar) -- ABER der Aufrufer muss `openHalfEdges` trotzdem
                // neu abfragen (meshTouched=true), siehe Healer.cs-Kommentar an beiden Aufrufstellen.
            }
        }
    }

    /// <summary>Prüft für GENAU EIN Kandidatenpaar, ob eine Fläche vollständig in der anderen
    /// geometrisch enthalten ist (siehe <see cref="IsContainedIn"/>), und entfernt sie dann
    /// (verifiziert, siehe <see cref="TryRemoveBlockIfSafe"/>). Bei gegenseitiger Enthaltung
    /// (praktisch deckungsgleich) entscheidet derselbe Survivor-Tie-Break wie
    /// <c>SurfaceMerge.SelectSurvivor</c>: die kleinere <see cref="SurfaceBlock.SourceSurfaceIndex"/>
    /// überlebt. Liefert <c>false</c> nur bei einem internen Stitching-Fehler (siehe
    /// <see cref="TryRemoveBlockIfSafe"/>); <paramref name="removed"/> = <c>false</c> ist der normale,
    /// erwartete Fall "keine Enthaltung" oder "Entfernung als unsicher verworfen".</summary>
    private static bool TryRemoveContainedPair(
        SolidMesh mesh, SurfaceBlock a, SurfaceBlock b, HealingLog? log, out bool removed)
    {
        removed = false;
        bool aInB = IsContainedIn(mesh, a, b);
        bool bInA = IsContainedIn(mesh, b, a);
        if (!aInB && !bInA)
            return true;

        SurfaceBlock inner, outer;
        if (aInB && bInA)
        {
            int aSource = a.SourceSurfaceIndex >= 0 ? a.SourceSurfaceIndex : int.MaxValue;
            int bSource = b.SourceSurfaceIndex >= 0 ? b.SourceSurfaceIndex : int.MaxValue;
            (inner, outer) = aSource <= bSource ? (b, a) : (a, b);
        }
        else if (aInB) { inner = a; outer = b; }
        else { inner = b; outer = a; }

        if (!TryRemoveBlockIfSafe(mesh, inner))
            return true; // Entfernung als unsicher verworfen -- beide Flächen bleiben unverändert.

        if (log is not null)
            if (outer.SourceSurfaceIndex != inner.SourceSurfaceIndex)
                log.SurfaceMerges.Add((outer.SourceSurfaceIndex, inner.SourceSurfaceIndex));
        removed = true;
        return true;
    }

    /// <summary>Entfernt <paramref name="inner"/> nur, wenn dies die Solid-weite Randkonsistenz
    /// nachweislich NICHT verschlechtert -- <see cref="IsContainedIn"/> ist ein reines
    /// Doppelpräzisions-Gate (siehe dessen Doku), keine harte Invariante, und kann bei realen DDn-
    /// Geometrien falsch-positiv sein (eine Fläche wird als "enthalten" erkannt, ragt aber minimal über
    /// den umschließenden Rand hinaus). Volle DDn-Messung (siehe doc/DevelopmentLog.md): ein
    /// ungeprüftes, permanentes Löschen führte zu 549 NEUEN <c>hole-closing-failed</c>-Fällen -- eine
    /// zu Unrecht entfernte Fläche hinterlässt eine echte Lücke, die vorher nicht existierte. Analog zu
    /// <see cref="TryVerifyUnionKeepsMeshStitched"/>: Ränder werden nur PROBEWEISE geleert (Dreiecke
    /// bleiben unangetastet, bis die Sicherheit erwiesen ist), solid-weit neu gestitcht und nur dann
    /// endgültig committet (Dreiecke gelöscht), wenn die Gesamtzahl offener Halbkanten dadurch STRIKT
    /// sinkt -- <paramref name="inner"/> hatte per Konstruktion (Kandidat aus <c>openHalfEdges</c>)
    /// selbst mindestens eine offene Kante, ein echt redundanter Duplikat-Rand darf also nie zu einer
    /// gleich hohen oder höheren Zahl führen. Andernfalls werden die Ränder wiederhergestellt.</summary>
    private static bool TryRemoveBlockIfSafe(SolidMesh mesh, SurfaceBlock inner)
    {
        if (!Stitching.TryStitchAll(mesh, out var before, out _))
            return false;
        int beforeCount = before.Count;

        var savedBoundary = inner.BoundaryRingStarts.ToArray();
        var savedExterior = inner.ExteriorBoundaryRingStarts.ToArray();
        var savedInterior = inner.InteriorBoundaryRingStarts.ToArray();
        inner.BoundaryRingStarts.Clear();
        inner.ExteriorBoundaryRingStarts.Clear();
        inner.InteriorBoundaryRingStarts.Clear();

        bool safe = Stitching.TryStitchAll(mesh, out var after, out _) && after.Count < beforeCount;

        if (!safe)
        {
            inner.BoundaryRingStarts.AddRange(savedBoundary);
            inner.ExteriorBoundaryRingStarts.AddRange(savedExterior);
            inner.InteriorBoundaryRingStarts.AddRange(savedInterior);
            return false;
        }

        foreach (var triangle in inner.TriangleIndices.ToArray())
            mesh.DeleteTriangle(triangle);
        inner.OriginalPointOfVertex.Clear();
        inner.PlaneFitGroups.Clear();
        inner.Count = 0;
        inner.FullyStitched = false;
        return true;
    }

    /// <summary>Prüft, ob JEDER Randpunkt von <paramref name="inner"/>s Außenring(en) innerhalb (oder
    /// auf dem Rand) von <paramref name="outer"/>s Außenring(en) liegt -- Ray-Casting mit einer
    /// kleinen, an <see cref="Precision.PointThreshold"/> orientierten Toleranz für Randnähe. Löcher
    /// werden bewusst ignoriert (seltener, konservativer Rand: eine fälschlich als "enthalten"
    /// erkannte Fläche in einem Loch von <paramref name="outer"/> würde die Vereinigung überspringen
    /// statt sie durchzuführen -- kein Korrektheitsrisiko, nur ein entgangener Sonderfall).</summary>
    private static bool IsContainedIn(SolidMesh mesh, SurfaceBlock inner, SurfaceBlock outer)
    {
        if (inner.ExteriorBoundaryRingStarts.Count == 0 || outer.ExteriorBoundaryRingStarts.Count == 0)
            return false;
        if (!TryProjectExteriorRings(mesh, outer, outer.Plane, out var outerRings))
            return false;

        foreach (var start in inner.ExteriorBoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, inner, start, out var ringEdges))
                return false;
            foreach (var edge in ringEdges)
            {
                var point3D = mesh.GetSurfacePoint(inner, mesh.OriginVertex(edge));
                var local = outer.Plane.ProjectToLocal(point3D);
                bool insideAny = false;
                foreach (var ring in outerRings)
                    if (PointInOrOnRing(ring, local))
                    {
                        insideAny = true;
                        break;
                    }
                if (!insideAny)
                    return false;
            }
        }
        return true;
    }

    /// <summary>Projiziert alle Außenring-Punkte von <paramref name="block"/> in die 2D-Basis von
    /// <paramref name="referencePlane"/> (nicht zwingend <paramref name="block"/>s eigene Ebene --
    /// beide zu vergleichenden Ringe müssen in DERSELBEN Basis liegen, auch wenn beide Ebenen
    /// unabhängig gefittet wurden).</summary>
    private static bool TryProjectExteriorRings(
        SolidMesh mesh, SurfaceBlock block, in Plane referencePlane, out List<Vector128<double>[]> rings)
    {
        rings = new List<Vector128<double>[]>(block.ExteriorBoundaryRingStarts.Count);
        foreach (var start in block.ExteriorBoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges))
                return false;
            var local = new Vector128<double>[ringEdges.Length];
            for (int i = 0; i < ringEdges.Length; i++)
                local[i] = referencePlane.ProjectToLocal(mesh.GetSurfacePoint(block, mesh.OriginVertex(ringEdges[i])));
            rings.Add(local);
        }
        return true;
    }

    /// <summary>Prüft, ob sich die Außenränder zweier koplanarer Flächen ECHT überschneiden
    /// (Kantenkreuzung oder ein Eckpunkt der einen liegt innerhalb/auf dem Rand der anderen) --
    /// der einzige Fall, für den eine Winding-Vereinigung fachlich sinnvoll ist (Nutzer-Vorgabe:
    /// NUR bereinigen, was sich tatsächlich überlappt). Reine Berührung ohne Kreuzung (z. B. eine
    /// gemeinsame Kante zweier eigentlich sauber benachbarter Flächen) zählt NICHT als Überlappung --
    /// dieser reguläre Nachbarfall wird bereits von <see cref="Stitching.CanPair"/> behandelt. Beide
    /// Ringmengen werden in DERSELBEN 2D-Basis projiziert (immer über <paramref name="a"/>s Ebene).</summary>
    private static bool RingsOverlap(SolidMesh mesh, SurfaceBlock a, SurfaceBlock b)
    {
        if (a.ExteriorBoundaryRingStarts.Count == 0 || b.ExteriorBoundaryRingStarts.Count == 0)
            return false;
        if (!TryProjectExteriorRings(mesh, a, a.Plane, out var ringsA))
            return false;
        if (!TryProjectExteriorRings(mesh, b, a.Plane, out var ringsB))
            return false;

        foreach (var ringA in ringsA)
            foreach (var ringB in ringsB)
            {
                foreach (var point in ringA)
                    if (PointInOrOnRing(ringB, point))
                        return true;
                foreach (var point in ringB)
                    if (PointInOrOnRing(ringA, point))
                        return true;
                for (int i = 0, j = ringA.Length - 1; i < ringA.Length; j = i++)
                    for (int k = 0, l = ringB.Length - 1; k < ringB.Length; l = k++)
                        if (SegmentsProperlyIntersect(
                            ringA[j][0], ringA[j][1], ringA[i][0], ringA[i][1],
                            ringB[l][0], ringB[l][1], ringB[k][0], ringB[k][1]))
                            return true;
            }
        return false;
    }

    /// <summary>Echte Kantenkreuzung (Segmente liegen strikt auf entgegengesetzten Seiten des jeweils
    /// anderen) -- ein reiner Berührungsfall (gemeinsamer Endpunkt, kollinear) zählt bewusst NICHT als
    /// Kreuzung, siehe <see cref="RingsOverlap"/>-Doku.</summary>
    private static bool SegmentsProperlyIntersect(
        double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        double d1 = Cross(cx, cy, dx, dy, ax, ay);
        double d2 = Cross(cx, cy, dx, dy, bx, by);
        double d3 = Cross(ax, ay, bx, by, cx, cy);
        double d4 = Cross(ax, ay, bx, by, dx, dy);
        return d1 != 0 && d2 != 0 && d3 != 0 && d4 != 0
            && (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0);
    }

    private static double Cross(double ox, double oy, double ax, double ay, double bx, double by)
        => ((ax - ox) * (by - oy)) - ((ay - oy) * (bx - ox));

    /// <summary>Standard-Ray-Casting (gerade Halbgerade in +U) mit Randtoleranz -- reines Gate, keine
    /// harte Invariante, deshalb bewusst Doppelte statt exakter Ganzzahl-Genauigkeit.</summary>
    private static bool PointInOrOnRing(Vector128<double>[] ring, Vector128<double> point)
    {
        double u = point[0], v = point[1];
        const double epsilon = 1e-6;
        bool inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            double ui = ring[i][0], vi = ring[i][1];
            double uj = ring[j][0], vj = ring[j][1];

            // Randnähe zählt als "innen" -- eine Fläche, deren Rand exakt auf dem umschließenden
            // Rand liegt (der Normalfall bei einer gemeinsamen Unterkante), soll als enthalten gelten.
            double distSq = DistancePointToSegmentSquared(u, v, ui, vi, uj, vj);
            if (distSq < epsilon * epsilon)
                return true;

            if (vi > v != vj > v)
            {
                double intersectU = ui + ((v - vi) / (vj - vi) * (uj - ui));
                if (u < intersectU)
                    inside = !inside;
            }
        }
        return inside;
    }

    private static double DistancePointToSegmentSquared(
        double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        double lengthSquared = (dx * dx) + (dy * dy);
        double t = lengthSquared > 1e-20 ? (((px - ax) * dx) + ((py - ay) * dy)) / lengthSquared : 0.0;
        t = Math.Clamp(t, 0.0, 1.0);
        double cx = ax + (t * dx), cy = ay + (t * dy);
        double ddx = px - cx, ddy = py - cy;
        return (ddx * ddx) + (ddy * ddy);
    }

    /// <summary>Robuste Koplanaritätsprüfung über Normalenrichtung UND Punkt-Ebenen-Abstand (nicht
    /// nur Richtung) -- zwei PARALLELE, aber unterschiedlich weit entfernte Ebenen (z. B. Innen-/
    /// Außenschale einer doppelschaligen Wand) sind ausdrücklich NICHT koplanar. Der Abstandstest
    /// funktioniert unabhängig vom Vorzeichen der Normalen: <see cref="Plane.DistanceToPoint"/>
    /// liefert bei entgegengesetzt orientierten, aber deckungsgleichen Ebenen ebenfalls ~0, da
    /// <c>Origin</c> der senkrechte Fußpunkt auf die jeweils EIGENE Ebene ist.</summary>
    private static bool IsCoplanar(in Plane a, in Plane b)
    {
        if (Math.Abs(a.NormalDot(b)) < CoplanarNormalDotThreshold)
            return false;
        return Math.Abs(b.DistanceToPoint(a.Origin)) < CoplanarDistanceThreshold;
    }

    private const double CoplanarDistanceThreshold = 1e-3;

    private static bool TryUnionGroup(
        in Precision precision, SolidMesh mesh, List<int> blockIndices, HealingLog? log,
        out UnionFailure failure)
    {
        failure = default;
        var blocks = blockIndices.Select(i => mesh.Blocks[i]).ToList();
        var (survivor, absorbed) = SelectSurvivor(blocks);

        var groups = new List<PlaneFitGroup>();
        foreach (var block in blocks)
            groups.AddRange(block.PlaneFitGroups);

        PlaneKind kind = survivor.SurfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General,
        };

        if (!TryFitGroups(in precision, mesh, groups, kind, survivor.Plane, out var refitted))
        {
            failure = new(HealingFailureReason.CoplanarUnionPlaneFitFailed, survivor.Index);
            return false;
        }
        if (!TryBuildUnionSurfaceData(mesh, blocks, refitted, out var data))
        {
            failure = new(HealingFailureReason.CoplanarUnionRingCollectFailed, survivor.Index);
            return false;
        }

        // Root-Cause-Fund an DESNALK0pc002jqy (siehe doc/DevelopmentLog.md): JEDES Blocks EIGENE
        // Ring-Daten sichern, BEVOR irgendetwas verändert wird -- ermöglicht einen ECHTEN Rollback.
        // Grund: solange die alten Original-Dreiecke von blockA/blockB noch existieren (vorher erst
        // in CommitTemporary gelöscht, also NACH einem erfolgreichen Ingest+Verify), kann die
        // constrained CDT-Einfügung der neuen Union-Fläche einen Steiner-Punkt auf eine Kante GENAU
        // dieser noch bestehenden alten Dreiecke setzen (spaltet sie in mehr Dreiecke auf). Scheitert
        // der Union-Versuch danach, entfernte das damalige Rollback nur die eigenen
        // Dreiecke von `temporary` -- die Aufspaltung von blockA/blockB blieb dauerhaft und still
        // bestehen (an einem realen DDn-Gebäude gemessen: 308 Dreiecke vor dem Versuch, 328 nach dem
        // fehlgeschlagenen, "zurückgerollten" Versuch). Das erklärte scheinbar unabhängige
        // `hole-closing-failed`-Regressionen auf völlig anderen Flächen.
        var originalData = new SurfaceRingData?[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            if (!TryBuildSingleBlockData(mesh, blocks[i], out var ownData))
            {
                failure = new(HealingFailureReason.CoplanarUnionRingCollectFailed, blocks[i].Index);
                return false;
            }
            originalData[i] = ownData;
        }

        // Jetzt sicher: Original-Dreiecke ALLER Gruppenmitglieder VORAB entfernen (nicht erst bei
        // Erfolg), damit die neue Union-Fläche in einen wirklich leeren Bereich einfügt -- kein
        // Steiner-Split auf fremde, noch bestehende Dreiecke mehr möglich.
        foreach (var block in blocks)
        {
            foreach (var triangle in block.TriangleIndices.ToArray())
                mesh.DeleteTriangle(triangle);
            block.BoundaryRingStarts.Clear();
            block.ExteriorBoundaryRingStarts.Clear();
            block.InteriorBoundaryRingStarts.Clear();
            block.OriginalPointOfVertex.Clear();
            block.Count = 0;
        }
        using var transaction = mesh.BeginBlockTransaction();
        var temporary = new SurfaceBlock
        {
            Index = new BlockId(mesh.Blocks.Count),
            SourceSurfaceIndex = survivor.SourceSurfaceIndex,
            OriginBuildingPartIndex = blocks.All(b => b.OriginBuildingPartIndex == survivor.OriginBuildingPartIndex)
                ? survivor.OriginBuildingPartIndex : -1,
            SurfaceType = survivor.SurfaceType,
            Start = new TriangleId(mesh.TriangleCount),
            Plane = refitted,
            ComponentId = survivor.ComponentId,
        };
        temporary.PlaneFitGroups.AddRange(groups);
        mesh.Blocks.Add(temporary);

        if (!SurfaceIngest.TryIngestOne(in precision, mesh, temporary, data))
        {
            // Erst zurueckrollen, DANN wiederherstellen -- sonst schnitte das Zurueckrollen die vom
            // Wiederherstellen frisch erzeugten Steiner-Vertices wieder ab.
            transaction.Rollback();
            RestoreOriginalBlocks(in precision, mesh, blocks, originalData!);
            failure = new(HealingFailureReason.CoplanarUnionIngestFailed, survivor.Index);
            return false;
        }
        temporary.Count = mesh.TriangleCount - temporary.Start.Value;

        // Sicherheitsnetz (Nutzer-Invariante 9), analog SurfaceMerge.TryVerifyMergeKeepsMeshStitched:
        // ein erfolgreicher CDT-Aufbau allein beweist nicht, dass die neue Union-Fläche weiterhin
        // exakt zu unveränderten DRITTEN Nachbarflächen passt.
        if (!TryVerifyUnionKeepsMeshStitched(mesh))
        {
            transaction.Rollback();
            RestoreOriginalBlocks(in precision, mesh, blocks, originalData!);
            failure = new(HealingFailureReason.CoplanarUnionRestitchFailed, survivor.Index);
            return false;
        }

        CommitTemporary(mesh, survivor, absorbed, temporary, refitted, groups);
        transaction.Commit();
        if (log is not null)
            foreach (var block in absorbed)
                if (survivor.SourceSurfaceIndex != block.SourceSurfaceIndex)
                    log.SurfaceMerges.Add((survivor.SourceSurfaceIndex, block.SourceSurfaceIndex));
        return true;
    }

    /// <summary>Baut <paramref name="block"/>s AKTUELLE Randringe (in seiner eigenen Ebene, unverändert)
    /// als eigenständige <see cref="SurfaceRingData"/> -- exakt das, was ein erneuter
    /// <see cref="SurfaceIngest.TryIngestOne"/>-Aufruf braucht, um den Block nach einem verworfenen
    /// Union-Versuch WIEDER genauso herzustellen, wie er vorher war.</summary>
    private static bool TryBuildSingleBlockData(SolidMesh mesh, SurfaceBlock block, out SurfaceRingData data)
    {
        data = null!;
        var polygons = new List<SurfacePolygonData>(block.BoundaryRingStarts.Count);
        foreach (var start in block.BoundaryRingStarts)
        {
            if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges) || ringEdges.Length < 3)
                return false;
            var vertices = new VertexId[ringEdges.Length];
            var originals = new int[ringEdges.Length];
            for (int i = 0; i < ringEdges.Length; i++)
            {
                var vertex = mesh.OriginVertex(ringEdges[i]);
                vertices[i] = vertex;
                originals[i] = mesh.GetOriginalPointIndex(block, vertex).Value;
            }
            polygons.Add(new SurfacePolygonData(new VertexRing(vertices, originals), []));
        }
        if (polygons.Count == 0)
            return false;
        data = new SurfaceRingData(block.Plane, [.. polygons], block.SurfaceType);
        return true;
    }

    /// <summary>Stellt jeden Block aus seinen VOR dem Union-Versuch gesicherten eigenen Ring-Daten
    /// wieder her (siehe <see cref="TryUnionGroup"/>-Kommentar zum Root-Cause-Fund). Kann praktisch
    /// nicht fehlschlagen -- dieselben Daten wurden vor dem Versuch bereits einmal erfolgreich
    /// eingefügt --, ein defensiver Fehlschlag hier bricht die Building-Heilung dennoch sauber ab,
    /// statt ein teilweise wiederhergestelltes Mesh zu hinterlassen (Nutzer-Invariante 9).</summary>
    private static void RestoreOriginalBlocks(
        in Precision precision, SolidMesh mesh, List<SurfaceBlock> blocks, SurfaceRingData[] originalData)
    {
        for (int i = 0; i < blocks.Count; i++)
        {
            blocks[i].Start = new TriangleId(mesh.TriangleCount);
            SurfaceIngest.TryIngestOne(in precision, mesh, blocks[i], originalData[i]);
            blocks[i].Count = mesh.TriangleCount - blocks[i].Start.Value;
        }
    }

    /// <summary>Prüft, ob das Solid nach Einfügen der neuen Union-Fläche vollständig gestitcht bleibt.
    /// Die Original-Blöcke müssen dafür NICHT temporär ausgeblendet
    /// werden -- <see cref="TryUnionGroup"/> hat ihre Ränder bereits VOR dem Ingest vollständig geleert
    /// (siehe dessen Kommentar zum Root-Cause-Fund), sie tragen also ohnehin nichts mehr zum
    /// Kantenabgleich bei.</summary>
    private static bool TryVerifyUnionKeepsMeshStitched(SolidMesh mesh)
        => Stitching.TryStitchAll(mesh, out var openHalfEdges, out _) && openHalfEdges.Count == 0;

    /// <summary>Wie <c>SurfaceMerge.SelectSurvivor</c>, auf N Flächen verallgemeinert: synthetische
    /// Flächen (<see cref="SurfaceType.None"/>) weichen immer zuerst, sonst überlebt die kleinste
    /// <see cref="SurfaceBlock.SourceSurfaceIndex"/> deterministisch.</summary>
    private static (SurfaceBlock Survivor, List<SurfaceBlock> Absorbed) SelectSurvivor(List<SurfaceBlock> blocks)
    {
        var ordered = blocks.OrderBy(static b => b.SurfaceType == SurfaceType.None ? 1 : 0)
            .ThenBy(static b => b.SourceSurfaceIndex >= 0 ? b.SourceSurfaceIndex : int.MaxValue)
            .ThenBy(static b => b.Index.Value)
            .ToList();
        return (ordered[0], ordered.Skip(1).ToList());
    }

    private static bool TryFitGroups(
        in Precision precision, SolidMesh mesh, List<PlaneFitGroup> groups, PlaneKind kind,
        in Plane survivorPlane, out Plane refitted)
    {
        int pointCount = 0;
        foreach (var group in groups)
            pointCount += group.OriginalPointIndices.Length + group.Vertices.Length;
        if (pointCount < 3 || groups.Count == 0)
        {
            refitted = default;
            return false;
        }

        var points = new Vector256<double>[pointCount];
        var offsets = new int[groups.Count + 1];
        int index = 0;
        for (int groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            offsets[groupIndex] = index;
            var group = groups[groupIndex];
            foreach (var original in group.OriginalPointIndices)
                points[index++] = mesh.OriginalPoints[original];
            foreach (var vertex in group.Vertices)
                points[index++] = mesh.GetSearchPoint(vertex);
        }
        offsets[^1] = index;

        // Wie SurfaceMerge: Outlier-Budget aus Precision; 3-Punkt-Gruppen haben in TryGrouped
        // ohnehin 0 erlaubte Outlier.
        if (!PlaneFit.TryGrouped(in precision, points, offsets, kind, out refitted))
            return false;
        if (kind != PlaneKind.Horizontal && refitted.NormalDot(survivorPlane) < 0)
            refitted = refitted.Flipped();
        return true;
    }

    /// <summary>Wie <c>SurfaceMerge.TryBuildUnionSurfaceData</c>, auf N Flächen verallgemeinert:
    /// ALLE gerichteten Randconstraints ALLER Gruppenmitglieder gehen gemeinsam in EINE CDT --
    /// gemeinsame Nähte heben ihren Winding-Übergang gegensinnig auf, Überlappungen erhalten
    /// |W| > 1 und bleiben Teil der Union (kein manuelles "wer gewinnt").</summary>
    private static bool TryBuildUnionSurfaceData(
        SolidMesh mesh, List<SurfaceBlock> blocks, in Plane plane, out SurfaceRingData data)
    {
        data = null!;
        var targetPlane = plane;
        int estimatedRings = blocks.Sum(static b => b.BoundaryRingStarts.Count);
        var polygons = new List<SurfacePolygonData>(estimatedRings);
        foreach (var block in blocks)
            if (!AddBlockRings(block))
                return false;
        if (polygons.Count == 0)
            return false;
        data = new SurfaceRingData(targetPlane, [.. polygons], blocks[0].SurfaceType);
        return true;

        bool AddBlockRings(SurfaceBlock block)
        {
            bool reverse = block.Plane.NormalDot(targetPlane) < 0;
            foreach (var start in block.BoundaryRingStarts)
            {
                if (!Stitching.TryCollectFixedRing(mesh, block, start, out var ringEdges)
                    || ringEdges.Length < 3)
                    return false;

                var vertices = new VertexId[ringEdges.Length];
                var originals = new int[ringEdges.Length];
                for (int i = 0; i < ringEdges.Length; i++)
                {
                    int sourceIndex = reverse ? ringEdges.Length - 1 - i : i;
                    var edge = ringEdges[sourceIndex];
                    var vertex = reverse ? mesh.DestVertex(edge) : mesh.OriginVertex(edge);
                    vertices[i] = vertex;
                    var original = PointIndex.None;
                    foreach (var candidate in blocks)
                    {
                        original = mesh.GetOriginalPointIndex(candidate, vertex);
                        if (original.HasValue) break;
                    }
                    originals[i] = original.Value;
                }
                polygons.Add(new SurfacePolygonData(new VertexRing(vertices, originals), []));
            }
            return true;
        }
    }

    private static void CommitTemporary(
        SolidMesh mesh, SurfaceBlock survivor, List<SurfaceBlock> absorbed, SurfaceBlock temporary,
        in Plane plane, List<PlaneFitGroup> groups)
    {
        bool fullyStitched = survivor.FullyStitched && absorbed.All(static b => b.FullyStitched);
        foreach (var triangle in survivor.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);
        foreach (var block in absorbed)
            foreach (var triangle in block.TriangleIndices.ToArray()) mesh.DeleteTriangle(triangle);

        survivor.BoundaryRingStarts.Clear();
        survivor.ExteriorBoundaryRingStarts.Clear();
        survivor.InteriorBoundaryRingStarts.Clear();
        survivor.OriginalPointOfVertex.Clear();
        survivor.PlaneFitGroups.Clear();

        foreach (var triangle in temporary.TriangleIndices.ToArray())
            mesh.ReassignTriangleSurface(triangle, survivor.Index);
        survivor.BoundaryRingStarts.AddRange(temporary.BoundaryRingStarts);
        survivor.ExteriorBoundaryRingStarts.AddRange(temporary.ExteriorBoundaryRingStarts);
        survivor.InteriorBoundaryRingStarts.AddRange(temporary.InteriorBoundaryRingStarts);
        foreach (var item in temporary.OriginalPointOfVertex)
            survivor.OriginalPointOfVertex.Add(item.Key, item.Value);
        survivor.PlaneFitGroups.AddRange(groups);
        survivor.OriginBuildingPartIndex = temporary.OriginBuildingPartIndex;
        survivor.Plane = plane;
        survivor.Start = temporary.Start;
        survivor.Count = temporary.Count;
        survivor.FullyStitched = fullyStitched;

        foreach (var block in absorbed)
        {
            block.BoundaryRingStarts.Clear();
            block.ExteriorBoundaryRingStarts.Clear();
            block.InteriorBoundaryRingStarts.Clear();
            block.OriginalPointOfVertex.Clear();
            block.PlaneFitGroups.Clear();
            block.Count = 0;
            block.FullyStitched = false;
        }

        mesh.Blocks.RemoveAt(temporary.Index);
    }
}

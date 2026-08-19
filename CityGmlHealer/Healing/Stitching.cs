using CityGmlElements.Elements;
using CityGmlGeometry;

using CityGmlHealer.Mesh;

using System.Linq;
using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 3: EIN globaler Durchlauf, ERST wenn alle Flächen in <see cref="SolidMesh"/> eingefügt UND
/// constrained sind (siehe <see cref="SurfaceIngest"/>). Sammelt je Fläche alle Randringe über ihre
/// fixierten Kanten (<see cref="TryCollectFixedRing"/>), gruppiert sie solid-weit nach ungeordnetem
/// Vertex-Paar und bestimmt per BFS je Zusammenhangskomponente, verwurzelt an einer Ground-Fläche
/// (nie gespiegelt), welche Flächen relativ zu ihren Rohdaten gespiegelt sind
/// (<see cref="PropagateOrientation"/>) -- Stitching (wer grenzt an wen) und Orientierungspropagation
/// sind hier bewusst EIN Schritt, kein zweiter Cross-Check-Durchlauf.
///
/// Eine gespiegelte Fläche bekommt sowohl ihre Ebene (<c>Plane.Flipped()</c>) ALS AUCH die Windung
/// ALLER ihrer Dreiecke umgekehrt (<see cref="SolidMesh.FlipBlockWinding"/>, Nutzer-Vorgabe: ein
/// Dreieck ist IMMER CCW in seinem aktuellen 2D-System, ein Ebenen-Flip allein würde das verletzen).
/// Unkritisch an dieser Stelle, weil noch keine Cross-Block-Twin-Verknüpfung existiert.
///
/// Randkanten mit nur EINEM Eigentümer sind ein echtes Loch im Solid (an <see cref="HoleClosing"/>
/// delegiert). Kanten mit ≥3 Eigentümern ODER einem von <see cref="CanPair"/> abgelehnten
/// Zweierpaar (deckungsgleiche statt komplementäre Flächen -- typisch eine je Solid komplett
/// duplizierte Trennwand zwischen zwei sich berührenden, aber TOPOLOGISCH GETRENNTEN Solids, z. B.
/// Haupthaus+Anbau oder zwei BuildingParts mit gemeinsamer Wand) werden über
/// <see cref="TryResolveGroupPairing"/> je Kante für sich per Perfect-Matching aufgelöst
/// (Herkunfts-Priorität als Tie-Break, siehe dessen Doku). Verbleibt dabei ein unverbundener
/// Eigentümer, ist das kein Fehler, sondern der erwartete Party-Wall-Fall -- die Kante wird wie ein
/// Loch behandelt (die eigene Shell findet dort entweder einen anderen echten Nachbarn oder braucht
/// einen kleinen Lochschluss); nur eine echt widersprüchliche Restauflösung wird ohne Änderung des
/// Mesh abgelehnt. Die Heilungseinheit ist damit das TOPOLOGISCHE SOLID, nicht der ursprüngliche
/// BuildingPart: ein einzelner (fehlerhafter) BuildingPart kann ebenso in mehrere Solids zerfallen
/// wie zwei getrennte BuildingParts zu einem verwachsen können, siehe <see cref="SurfaceBlock.ComponentId"/>.
/// Das gemeinsame, building-weite Vertex-Koordinatensystem (Dedup in <see cref="InitialGeometry"/>)
/// bleibt dabei über alle Solids hinweg geteilt -- nur die Solid-ZUGEHÖRIGKEIT wird hier getrennt.
///
/// Die gesamte Methode arbeitet transaktional: Paarungen, Komponenten, Flip-Paritäten und
/// FullyStitched-Status entstehen zunächst nur in Scratch-Arrays. Erst wenn ALLE Prüfungen erfolgreich
/// waren, werden Block-Metadaten und gegebenenfalls Winding/Plane gemeinsam aktualisiert.
/// </summary>
public static class Stitching
{
    internal readonly record struct StitchingFailure(
        HealingFailureReason Reason, BlockId Block = default, HalfEdgeId Edge = default,
        IReadOnlyList<(BlockId BlockA, BlockId BlockB)>? OrientationConflicts = null);
    private readonly record struct EdgeOwner(BlockId Block, HalfEdgeId HalfEdge);
    private readonly record struct SurfacePair(EdgeOwner First, EdgeOwner Second, bool SameDirection);

    /// <summary>
    /// <paramref name="openHalfEdges"/> sammelt alle Randkanten mit genau EINEM Eigentümer (echte
    /// Löcher im Solid) -- Rohmaterial für <see cref="HoleClosing"/>, das daraus geschlossene
    /// Randzyklen bildet (mehrere Flächen können gemeinsam den Rand EINES Lochs bilden).
    /// </summary>
    public static bool TryStitchAll(SolidMesh mesh, out List<HalfEdgeId> openHalfEdges)
        => TryStitchAll(mesh, out openHalfEdges, out _);

    internal static bool TryStitchAll(
        SolidMesh mesh, out List<HalfEdgeId> openHalfEdges, out StitchingFailure failure)
    {
        openHalfEdges = [];
        failure = default;
        int blockCount = mesh.Blocks.Count;
        if (blockCount == 0)
            return true;

        // 1. Pro Fläche jeden Ring über seine fixierten Kanten ablaufen.
        var ringsPerBlock = new List<HalfEdgeId[]>[blockCount];
        for (int bi = 0; bi < blockCount; bi++)
        {
            var block = mesh.Blocks[bi];
            var rings = new List<HalfEdgeId[]>(block.BoundaryRingStarts.Count);
            foreach (var start in block.BoundaryRingStarts)
            {
                if (!TryCollectFixedRing(mesh, block, start, out var ring))
                {
                    failure = new(HealingFailureReason.FixedRingInvalid, new BlockId(bi), start);
                    return false;
                }
                rings.Add(ring);
            }
            ringsPerBlock[bi] = rings;
        }

        // 2. Randkanten solid-weit nach ungeordnetem Vertex-Paar gruppieren.
        var owners = new Dictionary<(VertexId, VertexId), List<EdgeOwner>>();
        var seenBoundaryEdges = new BitSet(mesh.TriangleCount * 3);
        for (int bi = 0; bi < blockCount; bi++)
        {
            foreach (var ring in ringsPerBlock[bi])
            {
                foreach (var he in ring)
                {
                    if (seenBoundaryEdges.Contains(he))
                    {
                        failure = new(HealingFailureReason.BoundaryEdgeRepeated, new BlockId(bi), he);
                        return false;
                    }
                    seenBoundaryEdges.Set(he);
                    var a = mesh.OriginVertex(he); var b = mesh.DestVertex(he);
                    var key = a.Value < b.Value ? (a, b) : (b, a);
                    if (!owners.TryGetValue(key, out var list))
                        owners[key] = list = [];
                    list.Add(new EdgeOwner(new BlockId(bi), he));
                }
            }
        }

        // 3. Jede Eigentümergruppe EINER Kante für sich per Perfect-Matching auflösen (siehe
        // TryResolveGroupPairing-Doku für die Begründung, insbesondere warum eine vorab über
        // unzweideutige Paare aufgebaute Union-Find-Komponente NICHT ausreicht, sobald ein Block
        // AN JEDER seiner Randkanten ambig ist -- der Normalfall für eine je Solid vollständig
        // duplizierte Trennwand, siehe Testfall "TwoBuildingPartsWithDuplicatedPartyWallHealTo...").
        var pairs = new List<SurfacePair>();
        var pairedHalfEdges = new BitSet(mesh.TriangleCount * 3);
        foreach (var list in owners.Values)
        {
            if (list.Count == 1)
            {
                openHalfEdges.Add(list[0].HalfEdge);
                continue;
            }

            if (!TryResolveGroupPairing(mesh, list, out var resolvedPairs, out var stillOpen))
            {
                failure = new(HealingFailureReason.AmbiguousEdgeOwners, list[0].Block, list[0].HalfEdge);
                return false;
            }
            foreach (var (first, second) in resolvedPairs)
            {
                if (first.Block == second.Block)
                {
                    failure = new(HealingFailureReason.SameBlockEdgeOwners, first.Block, first.HalfEdge);
                    return false;
                }
                AddPair(mesh, first, second, pairs, pairedHalfEdges);
            }
            foreach (var owner in stillOpen)
                openHalfEdges.Add(owner.HalfEdge);
        }

        var adjacency = new List<(BlockId neighbor, bool sameDirection)>[blockCount];
        for (int i = 0; i < blockCount; i++) adjacency[i] = [];
        foreach (var pair in pairs)
        {
            adjacency[pair.First.Block].Add((pair.Second.Block, pair.SameDirection));
            adjacency[pair.Second.Block].Add((pair.First.Block, pair.SameDirection));
        }

        // 4. BFS je validierter Zusammenhangskomponente. Mehrfachkanten verbinden ausschließlich
        // Eigentümer innerhalb derselben vorläufigen Shell und niemals zwei berührende Solids.
        // Wurzel-Wahl
        // in drei Staffeln, je die sicherste zuerst:
        //   a) Ground -- Normale konstruktionsbedingt immer nach unten/aussen, nie spiegelbar.
        //   b) Roof mit eindeutig nach oben zeigender Normale (Nutzer-Vorgabe: genauso sicher
        //      unflip-bar wie Ground -- eine Komponente OHNE Ground, aber MIT Dach, ist normal, z. B.
        //      ein Anbau, dessen Bodenflaeche gar nicht separat modelliert ist).
        //   c) Beliebiger erster unbesuchter Block als Notbremse -- ein Solid nur aus Waenden ist
        //      topologisch unmoeglich (kein Boden/Dach zum Schliessen), kommt also praktisch nicht vor;
        //      falls doch, ist dessen Ausgangsorientierung nicht verifizierbar und bleibt unveraendert
        //      (Rohdaten-Konvention: Aussenflaechen zeigen bereits nach aussen).
        var visited = new bool[blockCount];
        var flip = new bool[blockCount];
        var componentOf = new int[blockCount];
        Array.Fill(componentOf, -1);
        int componentId = 0;
        var componentMembers = new List<int>();
        // Sammelt ALLE widersprüchlichen Flächenpaare über ALLE Komponenten hinweg, statt beim
        // ersten Fund abzubrechen (siehe PropagateOrientation-Doku für die Begründung: ein
        // ungerader Zyklus ist eine strukturelle, algorithmusunabhängige Eigenschaft des
        // Paritätsgraphen -- kein anderer Wurzel-/Reihenfolge-Versuch könnte ihn auflösen. Das
        // Sammeln dient ausschließlich einer aussagekräftigeren Diagnose, ändert aber nicht, OB
        // dieser Aufruf am Ende erfolgreich ist).
        var conflicts = new List<(BlockId BlockA, BlockId BlockB)>();

        // Zuerst ausschließlich Ground-Komponenten verankern. Eine kombinierte Schleife würde bei
        // kleinerem Blockindex versehentlich ein Roof wählen, obwohl dieselbe Shell einen eindeutig
        // nach unten orientierten Ground besitzt.
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi] || mesh.Blocks[bi].SurfaceType != SurfaceType.Ground)
                continue;
            componentMembers.Clear();
            PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers, conflicts);
            foreach (int m in componentMembers)
                componentOf[m] = componentId;
            componentId++;
        }
        // Komponenten ohne Ground an einem eindeutig aufwärts zeigenden Roof verankern. Nur die
        // gewählte Wurzel bleibt dabei unverändert; andere Roof-Flächen derselben Shell dürfen die
        // Topologie durchaus zum Flip zwingen (z. B. Untersichten/komplexe Dachgeometrien).
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi] || !IsUpwardRoof(mesh.Blocks[bi]))
                continue;
            componentMembers.Clear();
            PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers, conflicts);
            foreach (int m in componentMembers)
                componentOf[m] = componentId;
            componentId++;
        }
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (visited[bi])
                continue;
            componentMembers.Clear();
            PropagateOrientation(bi, adjacency, mesh, visited, flip, componentMembers, conflicts);
            foreach (int m in componentMembers)
                componentOf[m] = componentId;
            componentId++;
        }

        if (conflicts.Count > 0)
        {
            // Ein widersprüchliches Paar wird bei der symmetrischen Adjazenzliste von BEIDEN Seiten
            // erkannt (einmal beim Dequeue von A, einmal beim Dequeue von B) -- als ungeordnetes Paar
            // deduplizieren, damit die Diagnose jeden Widerspruch nur einmal nennt.
            var distinctConflicts = conflicts
                .Select(c => c.BlockA.Value < c.BlockB.Value ? c : (c.BlockB, c.BlockA))
                .Distinct()
                .ToList();
            failure = new(HealingFailureReason.OrientationConflict, distinctConflicts[0].Item1,
                OrientationConflicts: distinctConflicts);
            return false;
        }

        // 5. Ergebnis vollständig im Scratch-Zustand fertigstellen, danach gemeinsam anwenden.
        var fullyStitched = new bool[blockCount];
        for (int bi = 0; bi < blockCount; bi++)
            fullyStitched[bi] = ringsPerBlock[bi].Count > 0
                && ringsPerBlock[bi].All(ring => ring.All(he => pairedHalfEdges.Contains(he)));

        // Transaktionaler Commit: erst ab hier wird irgendein dauerhafter Mesh-/Blockzustand
        // verändert. Jeder vorherige Fehler hinterlässt das Gesamtmodell bitgenau unverändert.
        for (int bi = 0; bi < blockCount; bi++)
        {
            mesh.Blocks[bi].ComponentId = componentOf[bi];
            mesh.Blocks[bi].FullyStitched = fullyStitched[bi];
        }
        for (int bi = 0; bi < blockCount; bi++)
        {
            if (!flip[bi]) continue;
            var block = mesh.Blocks[bi];
            mesh.FlipBlockWinding(block);
            block.Plane = block.Plane.Flipped();
        }

        // openHalfEdges wurde bereits in Schritt 3 gesammelt, BEVOR obige Flips angewendet wurden.
        // FlipBlockWinding vertauscht Ecke 0↔1 (samt Fixed-Bits) je Dreieck eines geflippten Blocks --
        // ein vorher gemerkter Halbkantenindex zeigt seither auf die falsche (ggf. gar nicht mehr
        // fixierte) Ecke desselben Dreiecks. Ohne diese Nachfuehrung meldet der Rueckgabewert
        // scheinbar offene Randkanten, die tatsaechlich laengst gepaarte, interne Kanten sind.
        for (int i = 0; i < openHalfEdges.Count; i++)
        {
            var edge = openHalfEdges[i];
            var owner = new BlockId(mesh.TriSurface[SolidMesh.TriangleOf(edge)]);
            if (!owner.IsNone && flip[owner.Value])
                openHalfEdges[i] = SolidMesh.RemapAfterFlip(edge);
        }

        return true;
    }

    private static void AddPair(
        SolidMesh mesh,
        EdgeOwner first,
        EdgeOwner second,
        List<SurfacePair> pairs,
        BitSet pairedHalfEdges)
    {
        bool sameDirection = mesh.OriginVertex(first.HalfEdge) == mesh.OriginVertex(second.HalfEdge);
        pairs.Add(new SurfacePair(first, second, sameDirection));
        pairedHalfEdges.Set(first.HalfEdge);
        pairedHalfEdges.Set(second.HalfEdge);
    }

    /// <summary>
    /// Verhindert, dass zwei deckungsgleiche koplanare Flächen allein wegen identischer globaler
    /// Rand-IDs als Solid-Nachbarn gelten. Bei echten koplanaren Nachbarn zeigen die beiden
    /// flächeninneren Richtungen quer zur gemeinsamen Kante voneinander weg; bei einer Überdeckung
    /// zeigen sie auf dieselbe Seite. Nicht-koplanare Flächen dürfen regulär gepaart werden.
    /// </summary>
    private static bool CanPair(SolidMesh mesh, EdgeOwner first, EdgeOwner second)
    {
        var firstBlock = mesh.Blocks[first.Block];
        var secondBlock = mesh.Blocks[second.Block];
        if (Math.Abs(firstBlock.Plane.NormalDot(secondBlock.Plane)) < 1.0 - 1e-8)
            return true;

        var a = mesh.OriginVertex(first.HalfEdge);
        var b = mesh.DestVertex(first.HalfEdge);
        var edge = mesh.GetSearchPoint(b) - mesh.GetSearchPoint(a);
        double edgeLengthSquared = Vector256.Dot(edge, edge);
        if (!(edgeLengthSquared > 1e-24))
            return false;

        var firstMidpoint = (mesh.GetSurfacePoint(firstBlock, a) + mesh.GetSurfacePoint(firstBlock, b)) * 0.5;
        var secondMidpoint = (mesh.GetSurfacePoint(secondBlock, a) + mesh.GetSurfacePoint(secondBlock, b)) * 0.5;
        var firstApex = new VertexId(mesh.TriVerts[first.HalfEdge]);
        var secondApex = new VertexId(mesh.TriVerts[second.HalfEdge]);
        var firstInward = mesh.GetSurfacePoint(firstBlock, firstApex) - firstMidpoint;
        var secondInward = mesh.GetSurfacePoint(secondBlock, secondApex) - secondMidpoint;

        firstInward -= edge * (Vector256.Dot(firstInward, edge) / edgeLengthSquared);
        secondInward -= edge * (Vector256.Dot(secondInward, edge) / edgeLengthSquared);
        double firstLengthSquared = Vector256.Dot(firstInward, firstInward);
        double secondLengthSquared = Vector256.Dot(secondInward, secondInward);
        if (!(firstLengthSquared > 1e-24) || !(secondLengthSquared > 1e-24))
            return false;

        double cosine = Vector256.Dot(firstInward, secondInward)
            / Math.Sqrt(firstLengthSquared * secondLengthSquared);
        return cosine < -1e-8;
    }

    /// <summary>
    /// Löst die Eigentümer EINER geometrischen Kante (mindestens 2) in Paare auf. Der Normalfall (2
    /// Eigentümer, <see cref="CanPair"/> akzeptiert) ist trivial. Schwieriger sind Kanten mit mehr
    /// Eigentümern: eine je Solid komplett duplizierte Trennwand (siehe Typ-Doku) erzeugt an JEDER
    /// ihrer eigenen Randkanten eine 3- oder 4-Eigentümer-Gruppe, weil dort sowohl die eigene
    /// Nachbarfläche (Dach/Boden/Seitenwand DESSELBEN Solids) als auch die deckungsgleiche
    /// Wandkopie DES ANDEREN Solids UND dessen eigene Nachbarfläche zusammentreffen. Mehrere davon
    /// sind einzeln geometrisch gültige Paare (<see cref="CanPair"/> akzeptiert sowohl "Wand trifft
    /// eigenes Dach" als auch "Wand trifft fremden Boden", da unterschiedliche Ebenen nie als
    /// Überdeckung erkannt werden können) -- ein Perfect-Matching-Problem, das eine VORAB über
    /// andere Kanten aufgebaute Zusammenhangskomponente NICHT löst, wenn (wie hier) JEDE Randkante
    /// des betroffenen Blocks gleichermaßen ambig ist (kein "sicherer" Anker verfügbar).
    ///
    /// Das einzige robuste, von der (laut Nutzer-Vorgabe UNZUVERLÄSSIGEN) Input-Orientierung
    /// UNABHÄNGIGE Unterscheidungsmerkmal ist die HERKUNFT: zwei Eigentümer, deren Flächen aus
    /// DEMSELBEN ursprünglichen CityGML-BuildingPart stammen (<see cref="SurfaceBlock.OriginBuildingPartIndex"/>),
    /// werden bevorzugt gepaart -- innerhalb eines einzelnen, für sich genommen wohlgeformten
    /// BuildingParts ist eine Fläche so gut wie immer korrekt gegen ihre eigenen Nachbarn
    /// modelliert; die Mehrdeutigkeit entsteht erst durch das Building-weite Zusammenführen
    /// mehrerer Teile. Das ist KEINE Aussage "gleicher BuildingPart = gleiches Solid" (ein einzelner
    /// fehlerhafter BuildingPart kann weiterhin aus mehreren Solids bestehen, siehe CLAUDE.md) --
    /// die Herkunft dient hier ausschließlich als lokales Tie-Break-Kriterium für eine sonst
    /// mehrdeutige Kantenzuordnung, nicht als Regel für die Solid-Zugehörigkeit selbst (die bleibt
    /// Ergebnis der anschließenden BFS-Paritätspropagation).
    ///
    /// Bleiben nach dieser priorisierten Paarung mehrere Eigentümer unverbunden UND existiert
    /// zwischen zweien davon noch ein gültiges, aber nicht gewähltes Kandidatenpaar, ist die
    /// Auflösung nicht eindeutig (liefert <c>false</c>, echter Fehlerfall). Bleibt dagegen höchstens
    /// einer je verbleibendem "Rest" ohne widersprüchliche Alternative übrig, ist das kein Fehler,
    /// sondern der erwartete Party-Wall-Fall: die verbleibende Randkante wird wie ein Loch behandelt
    /// (<paramref name="stillOpen"/>) -- entweder findet die eigene Shell an dieser Stelle einen
    /// anderen echten Nachbarn (dann taucht der Vertex an einer benachbarten Kante erneut auf) oder
    /// es bleibt ein echtes, kleines Loch, das <see cref="HoleClosing"/> schließt.
    /// </summary>
    private static bool TryResolveGroupPairing(
        SolidMesh mesh, List<EdgeOwner> owners,
        out List<(EdgeOwner First, EdgeOwner Second)> pairs, out List<EdgeOwner> stillOpen)
    {
        var resolvedPairs = new List<(EdgeOwner, EdgeOwner)>();
        stillOpen = [];
        int n = owners.Count;
        var used = new bool[n];
        var samePartCandidates = new List<(int i, int j)>();
        var crossPartCandidates = new List<(int i, int j)>();
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                if (owners[i].Block == owners[j].Block || !CanPair(mesh, owners[i], owners[j]))
                    continue;
                int firstOrigin = mesh.Blocks[owners[i].Block].OriginBuildingPartIndex;
                int secondOrigin = mesh.Blocks[owners[j].Block].OriginBuildingPartIndex;
                bool sameOrigin = firstOrigin >= 0 && firstOrigin == secondOrigin;
                (sameOrigin ? samePartCandidates : crossPartCandidates).Add((i, j));
            }
        }

        void Match(List<(int i, int j)> candidates)
        {
            foreach (var (i, j) in candidates)
            {
                if (used[i] || used[j]) continue;
                used[i] = used[j] = true;
                resolvedPairs.Add((owners[i], owners[j]));
            }
        }
        Match(samePartCandidates);
        Match(crossPartCandidates);

        for (int i = 0; i < n; i++)
            if (!used[i]) stillOpen.Add(owners[i]);

        for (int a = 0; a < stillOpen.Count; a++)
            for (int b = a + 1; b < stillOpen.Count; b++)
                if (stillOpen[a].Block != stillOpen[b].Block && CanPair(mesh, stillOpen[a], stillOpen[b]))
                {
                    pairs = resolvedPairs;
                    return false; // Noch ein ungenutztes gültiges Paar übrig -- echt mehrdeutig.
                }

        pairs = resolvedPairs;
        return true;
    }

    private static bool IsUpwardRoof(SurfaceBlock block)
        => block.SurfaceType == SurfaceType.Roof && block.Plane.Normal[2] > 0.5;

    /// <summary>
    /// BFS-Paritätspropagation ab <paramref name="root"/>: <paramref name="root"/> selbst bekommt
    /// <c>flip=false</c>. Für jede Kante mit <c>sameDirection=true</c> muss der Nachbar den
    /// ENTGEGENGESETZTEN Flip-Status wie die aktuelle Fläche haben (beide Flächen traversieren die
    /// gemeinsame physische Kante in gleicher Richtung -- bei konsistent orientierten Rohdaten
    /// traversieren benachbarte Flächen sie eigentlich entgegengesetzt), bei
    /// <c>sameDirection=false</c> denselben.
    ///
    /// Ein Widerspruch (Ground müsste gespiegelt werden, oder zwei bereits besuchte Flächen fordern
    /// widersprüchliche Paritäten voneinander) ist ein ECHTER ungerader Zyklus im Paritätsgraphen --
    /// eine strukturelle, algorithmusunabhängige Eigenschaft (2-Färbbarkeit eines Zyklus hängt nur
    /// von der Parität der Anzahl „muss-differieren"-Kanten ab, niemals von Traversierungsreihenfolge
    /// oder Wurzelwahl; ein einzelnes falsch gewickeltes Flächenelement kann nachweislich nie einen
    /// ungeraden Zyklus in einem vorher widerspruchsfreien Graphen erzeugen, da das Spiegeln EINER
    /// Fläche die Anzahl widersprüchlicher Kanten immer um eine GERADE Zahl ändert). Eine
    /// vollständig widerspruchsfreie automatische Auflösung ist deshalb ohne Raten, welche Fläche in
    /// den Rohdaten falsch ist, unmöglich (Nutzer-Entscheidung 17. Juli 2026: nur die Diagnose
    /// verbessern, nicht versuchen „aufzulösen"). Statt beim ERSTEN Widerspruch abzubrechen, wird er
    /// in <paramref name="conflicts"/> vermerkt und die BFS läuft unverändert weiter -- Ground bleibt
    /// dabei immer bei <c>flip=false</c> (nie gespiegelt), ein bereits besuchter Nachbar behält seine
    /// zuerst zugewiesene Parität. Ob <paramref name="conflicts"/> am Ende leer ist, entscheidet der
    /// Aufrufer über Erfolg/Fehlschlag der gesamten Komponente.
    /// </summary>
    private static void PropagateOrientation(
        int root,
        List<(BlockId neighbor, bool sameDirection)>[] adjacency,
        SolidMesh mesh,
        bool[] visited,
        bool[] flip,
        List<int> componentMembers,
        List<(BlockId BlockA, BlockId BlockB)> conflicts)
    {
        visited[root] = true;
        flip[root] = false;
        componentMembers.Add(root);

        var queue = new Queue<int>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            foreach (var (neighbor, sameDirection) in adjacency[current])
            {
                bool expectedFlip = sameDirection ? !flip[current] : flip[current];

                if (!visited[neighbor.Value])
                {
                    if (expectedFlip && mesh.Blocks[neighbor].SurfaceType == SurfaceType.Ground)
                    {
                        // Ground ist konstruktiv nach unten orientiert und gesperrt -- trotzdem mit
                        // dem erzwungenen flip=false in den Baum aufnehmen, damit die BFS über den
                        // Rest der Komponente vollständig weiterlaufen kann.
                        conflicts.Add((new BlockId(current), neighbor));
                        visited[neighbor.Value] = true;
                        flip[neighbor.Value] = false;
                        componentMembers.Add(neighbor.Value);
                        queue.Enqueue(neighbor.Value);
                        continue;
                    }

                    visited[neighbor.Value] = true;
                    flip[neighbor.Value] = expectedFlip;
                    componentMembers.Add(neighbor.Value);
                    queue.Enqueue(neighbor.Value);
                }
                else if (flip[neighbor.Value] != expectedFlip)
                    conflicts.Add((new BlockId(current), neighbor)); // Paritaetswiderspruch, siehe Typ-Doku oben.
            }
        }
    }

    /// <summary>
    /// Läuft den Ring ab <paramref name="start"/> über dessen eigene Real↔Ghost-Randkette ab. Die
    /// Ghost-Topologie bestimmt die Fortsetzung eindeutig; mehrere Ringe dürfen denselben Vertex
    /// berühren, ohne dadurch fälschlich als non-manifold zu gelten.
    /// </summary>
    internal static bool TryCollectFixedRing(SolidMesh mesh, SurfaceBlock block, HalfEdgeId start, out HalfEdgeId[] ring)
    {
        ring = [];
        if (start.Value < 0 || start.Value >= mesh.TriVerts.Count || !mesh.IsFixed(start)
            || mesh.TriSurface[SolidMesh.TriangleOf(start)] != block.Index)
            return false;

        var result = new List<HalfEdgeId>();
        var current = start;
        int guard = block.TriangleIndices.Count + 1;
        do
        {
            if (guard-- <= 0 || !mesh.IsFixed(current)
                || mesh.TriSurface[SolidMesh.TriangleOf(current)] != block.Index)
                return false;
            result.Add(current);
            current = mesh.NextBoundaryHalfEdge(current);
        } while (current != start);
        if (result.Count < 3)
            return false;
        ring = [.. result];
        return true;
    }

    /// <summary>Baut den eindeutigen Origin→Fixed-Halbkante-Index eines Blocks einmalig auf. Der
    /// Aufrufer darf Dictionary und Kapazität über viele Blocks hinweg wiederverwenden.</summary>
    internal static bool TryBuildFixedRingIndex(
        SolidMesh mesh, SurfaceBlock block, Dictionary<VertexId, HalfEdgeId> byOrigin)
    {
        byOrigin.Clear();
        // Lokale Origin -> fixierte Halbkante. Mehr als eine ausgehende Randkante desselben Blocks
        // an einem Vertex wäre eine Verzweigung/non-manifold Kontur und darf nicht durch willkürliche
        // Wahl der "ersten" Kante verborgen werden.
        // TriangleIndices statt [Start,Count)-Bereich -- siehe SurfaceBlock.Start-Doku, warum ein
        // reiner Zahlenbereich nach mesh-weitem Slot-Recycling nicht mehr verlässlich ist (genau das
        // war die Ursache für die vielen scheinbar offenen Randkanten bei eigentlich geschlossenen
        // Gebäuden).
        foreach (var t in block.TriangleIndices)
        {
            for (int c = 0; c < 3; c++)
            {
                var he = t.Edge(c);
                if (!mesh.IsFixed(he))
                    continue;
                var origin = mesh.OriginVertex(he);
                if (origin == VertexId.Ghost || mesh.DestVertex(he) == VertexId.Ghost
                    || !byOrigin.TryAdd(origin, he))
                    return false;
            }
        }
        return true;
    }

    /// <summary>Läuft einen Ring über einen bereits validierten Fixed-Kantenindex ab. Die
    /// funktionale Origin→Kante-Abbildung benötigt kein separates Visited-Bitset: jeder fremde
    /// Zyklus überschreitet den durch die Indexgröße begrenzten Guard.</summary>
    internal static bool TryCollectFixedRing(
        SolidMesh mesh, SurfaceBlock block, HalfEdgeId start,
        Dictionary<VertexId, HalfEdgeId> byOrigin, List<HalfEdgeId> result)
    {
        result.Clear();
        if (start.Value < 0 || start.Value >= mesh.TriVerts.Count
            || !mesh.IsFixed(start)
            || mesh.TriSurface[SolidMesh.TriangleOf(start)] != block.Index)
            return false;

        var current = start;
        int guard = byOrigin.Count + 1;
        while (guard-- > 0)
        {
            result.Add(current);

            var dest = mesh.DestVertex(current);
            if (dest == mesh.OriginVertex(start))
            {
                if (result.Count < 3)
                    return false;
                return true;
            }

            if (!byOrigin.TryGetValue(dest, out current))
                return false;
        }

        return false;
    }
}

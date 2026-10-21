# Processing Overview
```mermaid
swimlane-beta TB
subgraph Phase
    InitialGeometry ~~~
    SurfaceIngest ~~~
    Stitching["Stitching and Boundary Alignment"] ~~~
    HoleClosing ~~~
    Restitching ~~~
    SurfaceMerge ~~~
    CollinearCleanup ~~~
    CoordinateRepair ~~~
    Export
end

subgraph Processing
    TryPrepare --> TryCreateMapping
    TryIngestAll --> BuildingPartSurfaceOffsets

    TryStitchAll --> TryAlignOpenBoundaries --> TryStitchAll
    TryAlignOpenBoundaries --> TryUnionOpenBoundaryGroups --> TryStitchAll --> HoleClosing

    HoleClosing --> TryCloseRemainingHoles --> Restitching

    SurfaceMerge --> MergeCoplanarNeighbors --> ConsolidateCoplanarWalls --> CollinearCleanup
    CollinearCleanup --> TrySimplifySolidEdges --> CoordinateRepair
    CoordinateRepair --> TryRecalculateMultiPlanePoints --> Export

    Export --> TryCreateHealedBuildingParts --> ResolveMergedAbsorbed
end

subgraph ForEach Buildingpart
    TryBuildOnePart
end

subgraph ForEach Surface
    TryCollectRing --> TryFitPlane --> SurfaceIngest
    AddFitGroup --> TryIngestOne --> SplitDisconnectedPatches --> Stitching
    ResolveSourceSurface
    ResolveSourceSurface --> TryAddTriangulatedSurface
    ResolveSourceSurface --> TryAddPolygonSurfaces
    TryAddPolygonSurfaces --> TryCollectAllSplitBoundaryVertexRings
    TryAddPolygonSurfaces --> TryCollectExportRing
    TryAddTriangulatedSurface --> ResolveComponentIdentity
    TryCollectAllSplitBoundaryVertexRings --> ResolveComponentIdentity
    TryCollectExportRing --> ResolveComponentIdentity
end

InitialGeometry --> TryPrepare
TryCreateMapping --> TryCollectRing
BuildingPartSurfaceOffsets --> AddFitGroup
SurfaceIngest --> TryIngestAll
Stitching --> TryStitchAll
Restitching --> TryStitchAll --> TryCloseRemainingHoles
TryCloseRemainingHoles --> SurfaceMerge
ResolveMergedAbsorbed --> TryBuildOnePart --> ResolveSourceSurface


%% Funktionslinks und -Beschreibungen:
click TryCreateMapping "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlGeometry/Deduplication.cs?plain=1" " 
<summary> <para><strong>Deduplication:</strong></para> Gruppiert Punkte, die maximal <paramref name='tolerance'/> auseinanderliegen, in Cluster. <para> <strong>Phase 1:</strong> Punkte werden anhand ihrer ursprünglichen Position in Voxels gruppiert. Benachbarte Voxels werden für Punkte an Voxel-Grenzen mitgeprüft (14 Offsets statt 26 für Effizienz). </para> <para> <strong>Phase 2:</strong> Cluster-Zentren werden gerundet und Cluster mit identischem Rasterpunkt verbunden (sichert Korrektheit bei Punkten an Voxel-Grenzen). </para> <para> <strong>Ergebnis:</strong> Dichte, deterministische Vertex-IDs (sortiert nach kleinstem Cluster-Mitglied), vollständige Mitgliedschafts-Listen und Statistik über Cluster mit echten Lücken (>0 Abstand). Keine Originalkoordinaten werden als Repräsentanten verwendet – nur virtuelle Cluster-IDs. </para>
" _self

click TryCollectRing "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/InitialGeometry.cs?plain=1" " 
<summary> Sammelt einen Ring in GLOBALEN (Building-weiten) Vertex-/Originalpunkt-Indizes. <paramref name='pointOffset'/> ist <see cref='Building.BuildingPartPointOffsets'/> des jeweiligen Teils -- <paramref name='buildingPart'/>s eigene <c>PosListPointIndices</c> bleiben bewusst lokal (0-basiert relativ zu <c>buildingPart.Points</c>), müssen hier aber in globale Indizes in <c>building.Points</c> übersetzt werden, da <paramref name='vertexMap'/> und die BitSets bereits Building-weit sind.
" _self

click TryFitPlane "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/InitialGeometry.cs?plain=1" " 
<summary> Nutzer-Vorgabe (18. Juli 2026): eine als <see cref='SurfaceType.Roof'/> getaggte, aber tatsächlich vertikale Fläche ist eine Fehlkategorisierung in den Rohdaten -- eine Dachfläche kann physikalisch nicht senkrecht sein, das ist immer eine Wand. Ein <see cref='SurfaceType.Ground'/> braucht diese Prüfung NICHT: <see cref='PlaneFit.TryHorizontal'/> schließt eine tatsächlich vertikale Fläche bereits strukturell aus (kein horizontaler Fit möglich), eine analoge Fehlkategorisierung würde dort schon als <c>initial-geometry-failed</c> auffallen statt still durchzurutschen. Dreistufig: ein grober, bewusst zu großzügiger Vorfilter (keine false negatives) entscheidet nur, ob sich <see cref='PlaneFit.TryVertical'/> überhaupt lohnt; dessen Erfolg allein reicht NICHT (siehe <see cref='VerticalFitIsCredible'/>-Doku); erst deren zusätzliche, relative Plausibilitätsprüfung löst die Umklassifizierung tatsächlich aus. Bedingungslos angewendet (keine Rücksicht auf einen konkreten Fehlerfall) -- vereinfacht in der Folge auch <see cref='Stitching'/>s Orientierungsannahmen: eine 'echte' Roof-Fläche ist danach IMMER eindeutig (nie spiegelbar) orientiert, genau wie Ground.
" _self

click TryIngestAll "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/SurfaceIngest.cs?plain=1" " 
<summary> Phase 2: jede Fläche unabhängig in <see cref='SolidMesh'/> einfügen (unconstrained Delaunay- Triangulation + Ring-Kanten als Constraints, siehe <see cref='SolidMesh.InsertPoint'/> / <see cref='SolidMesh.TryConstrainSegmentSnapped'/>). JEDER Fehlschlag (Punkt nicht einfügbar, Kante nicht constrainbar) bricht die Heilung dieses BuildingParts sauber ab, statt still mit einer korrupten Randkontur weiterzumachen -- ein fehlgeschlagener Punkt/eine fehlgeschlagene Kante lässt die betroffene Fläche sonst mit einer Randkontur zurück, die nicht mehr exakt zu ihren Nachbarn passt (führt zu scheinbar riesigen 'Löchern' beim Stitching, die in Wirklichkeit keine sind).
" _self

click BuildingPartSurfaceOffsets "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlElements/Elements/Building.cs?plain=1" " 
Keine Beschreibung in der .cs-Datei für 'BuildingPartSurfaceOffsets' hinterlegt.
" _self

click TryIngestOne "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/SurfaceIngest.cs?plain=1" " 
<summary> Auch für synthetische, beim Lochschluss erzeugte Surfaces genutzt. Der Block muss zu diesem Zeitpunkt leer sein: keine Dreiecke und keine <see cref='SurfaceBlock.BoundaryRingStarts'/>.
" _self

click SplitDisconnectedPatches "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/SurfaceIngest.cs?plain=1" " 
<summary> Eine semantische CityGML-Surface darf mehrere getrennte Polygone enthalten. Für Stitching sind das jedoch unabhängige Patches: Sie können zu verschiedenen Solids gehören oder relativ zur gemeinsamen Fit-Ebene unterschiedliche Flip-Paritäten benötigen. Jeder Zusammenhang erhält daher einen eigenen SurfaceBlock mit demselben SourceSurfaceIndex; der Export führt diese Patches innerhalb eines Ausgabe-Solids wieder semantisch zusammen.
" _self

click TryStitchAll "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/Stitching.cs?plain=1" " 
<summary> <paramref name='openHalfEdges'/> sammelt alle Randkanten mit genau EINEM Eigentümer (echte Löcher im Solid) -- Rohmaterial für <see cref='HoleClosing'/>, das daraus geschlossene Randzyklen bildet (mehrere Flächen können gemeinsam den Rand EINES Lochs bilden).
" _self

click TryResolveGroupPairing "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/Stitching.cs?plain=1" " 
<summary> Löst die Eigentümer EINER geometrischen Kante (mindestens 2) in Paare auf. Der Normalfall (2 Eigentümer, <see cref='CanPair'/> akzeptiert) ist trivial. Schwieriger sind Kanten mit mehr Eigentümern: eine je Solid komplett duplizierte Trennwand (siehe Typ-Doku) erzeugt an JEDER ihrer eigenen Randkanten eine 3- oder 4-Eigentümer-Gruppe, weil dort sowohl die eigene Nachbarfläche (Dach/Boden/Seitenwand DESSELBEN Solids) als auch die deckungsgleiche Wandkopie DES ANDEREN Solids UND dessen eigene Nachbarfläche zusammentreffen. Mehrere davon sind einzeln geometrisch gültige Paare (<see cref='CanPair'/> akzeptiert sowohl 'Wand trifft eigenes Dach' als auch 'Wand trifft fremden Boden', da unterschiedliche Ebenen nie als Überdeckung erkannt werden können) -- ein Perfect-Matching-Problem, das eine VORAB über andere Kanten aufgebaute Zusammenhangskomponente NICHT löst, wenn (wie hier) JEDE Randkante des betroffenen Blocks gleichermaßen ambig ist (kein 'sicherer' Anker verfügbar). Das einzige robuste, von der (laut Nutzer-Vorgabe UNZUVERLÄSSIGEN) Input-Orientierung UNABHÄNGIGE Unterscheidungsmerkmal ist die HERKUNFT: zwei Eigentümer, deren Flächen aus DEMSELBEN ursprünglichen CityGML-BuildingPart stammen (<see cref='SurfaceBlock.OriginBuildingPartIndex'/>), werden bevorzugt gepaart -- innerhalb eines einzelnen, für sich genommen wohlgeformten BuildingParts ist eine Fläche so gut wie immer korrekt gegen ihre eigenen Nachbarn modelliert; die Mehrdeutigkeit entsteht erst durch das Building-weite Zusammenführen mehrerer Teile. Das ist KEINE Aussage 'gleicher BuildingPart = gleiches Solid' (ein einzelner fehlerhafter BuildingPart kann weiterhin aus mehreren Solids bestehen) -- die Herkunft dient hier ausschließlich als lokales Tie-Break-Kriterium für eine sonst mehrdeutige Kantenzuordnung, nicht als Regel für die Solid-Zugehörigkeit selbst (die bleibt Ergebnis der anschließenden BFS-Paritätspropagation). Bleiben nach dieser priorisierten Paarung mehrere Eigentümer unverbunden UND existiert zwischen zweien davon noch ein gültiges, aber nicht gewähltes Kandidatenpaar, ist die Auflösung nicht eindeutig (liefert <c>false</c>, echter Fehlerfall). Bleibt dagegen höchstens einer je verbleibendem 'Rest' ohne widersprüchliche Alternative übrig, ist das kein Fehler, sondern der erwartete Party-Wall-Fall: die verbleibende Randkante wird wie ein Loch behandelt (<paramref name='stillOpen'/>) -- entweder findet die eigene Shell an dieser Stelle einen anderen echten Nachbarn (dann taucht der Vertex an einer benachbarten Kante erneut auf) oder es bleibt ein echtes, kleines Loch, das <see cref='HoleClosing'/> schließt.
" _self

click PropagateOrientation "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/Stitching.cs?plain=1" " 
<summary> BFS-Paritätspropagation ab <paramref name='root'/>: <paramref name='root'/> selbst bekommt <c>flip=false</c>. Für jede Kante mit <c>sameDirection=true</c> muss der Nachbar den ENTGEGENGESETZTEN Flip-Status wie die aktuelle Fläche haben (beide Flächen traversieren die gemeinsame physische Kante in gleicher Richtung -- bei konsistent orientierten Rohdaten traversieren benachbarte Flächen sie eigentlich entgegengesetzt), bei <c>sameDirection=false</c> denselben. Ein Widerspruch (Ground müsste gespiegelt werden, oder zwei bereits besuchte Flächen fordern widersprüchliche Paritäten voneinander) ist ein ECHTER ungerader Zyklus im Paritätsgraphen -- eine strukturelle, algorithmusunabhängige Eigenschaft (2-Färbbarkeit eines Zyklus hängt nur von der Parität der Anzahl „muss-differieren'-Kanten ab, niemals von Traversierungsreihenfolge oder Wurzelwahl; ein einzelnes falsch gewickeltes Flächenelement kann nachweislich nie einen ungeraden Zyklus in einem vorher widerspruchsfreien Graphen erzeugen, da das Spiegeln EINER Fläche die Anzahl widersprüchlicher Kanten immer um eine GERADE Zahl ändert). Eine vollständig widerspruchsfreie automatische Auflösung ist deshalb ohne Raten, welche Fläche in den Rohdaten falsch ist, unmöglich (Nutzer-Entscheidung 17. Juli 2026: nur die Diagnose verbessern, nicht versuchen „aufzulösen'). Statt beim ERSTEN Widerspruch abzubrechen, wird er in <paramref name='conflicts'/> vermerkt und die BFS läuft unverändert weiter -- Ground bleibt dabei immer bei <c>flip=false</c> (nie gespiegelt), ein bereits besuchter Nachbar behält seine zuerst zugewiesene Parität. Ob <paramref name='conflicts'/> am Ende leer ist, entscheidet der Aufrufer über Erfolg/Fehlschlag der gesamten Komponente.
" _self

click TryAlignOpenBoundaries "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/HoleClosing.cs?plain=1" " 
<summary>Abgeleitete Loch-Semantik aus den angrenzenden offenen Kanten.</summary> private enum HoleFillKind { None, Wall, Ground, Roof, } internal readonly record struct BoundaryAlignmentFailure( FailureReason Reason, BlockId Block = default, HalfEdgeId Edge = default, VertexId Vertex = default); <summary> Vereinheitlicht kollineare offene Ränder, bevor sie als echte Löcher interpretiert werden. Für A-C gegenüber A-B-C wird B ausschließlich in die gröbere Kontur eingefügt. Alle Kandidaten und Ersatz-CDTs werden vor dem gemeinsamen Commit geprüft; <paramref name='changed'/> verlangt danach ein erneutes vollständiges Stitching.
" _self

click MergeCoplanarNeighbors "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/SurfaceMerge.cs?plain=1" " 
<summary> Phase 5: Verschmilzt ausschließlich direkt benachbarte, bereits gestitchte Surfaces derselben Solid- Komponente. Zulässig sind gleiche <see cref='SurfaceType'/>s sowie Kombinationen mit einer durch <see cref='HoleClosing'/> erzeugten <see cref='SurfaceType.None'/>-Fläche. Ein Merge ist transaktional: gemeinsamer gruppierter Plane-Fit, neue Randpolygone und eine vollständige constrained Neu-Triangulation entstehen zuerst in einem temporären Block. Erst nach deren Erfolg werden beide alten Triangulationen ersetzt. Damit bleiben keine inneren Seam-Kanten, Constraints oder Dreiecke zurück; reine Seam-Vertices entfallen automatisch. <b>Koplanarität ohne Normalen-Zwang:</b> Der Joint-Fit behält das Outlier-Budget (Default 1/3; Dreiecke 0) für Ausreißer. Wir vermeiden Firstdach-Falschmerges indem wir die gemeinsamen Naht-Vertices aus den Fit-Gruppen entfernen, sofern genügend andere Punkte für einen Fit übrig bleiben. Ein Merge wird nur akzeptiert, wenn alle Naht-Vertices innerhalb der Toleranz auf der gefitteten Ebene liegen. Danach wird die endgültige Ebene mit allen Vertices erneut gefittet, um die Naht-Vertices in der endgültigen Ebene zu berücksichtigen. Reine Dieder-/Normalen-Tests entfallen bewusst: bei Sliver-Flächen ist die Normale unzuverlässig. Ein erfolgreicher CDT-Aufbau des temporären Union-Blocks beweist allein noch nicht, dass die neue Fläche weiterhin exakt zu unveränderten Nachbarflächen passt: die Snap-Rounding-Konfliktauflösung beim Constrainen (<see cref='SolidMesh.TryConstrainSegmentSnapped'/>) kann in seltenen Fällen einen neuen, geometrisch fast deckungsgleichen Vertex statt eines bereits vorhandenen echten Solid- Eckpunkts einfügen und dabei dessen ursprüngliche Randkanten verwaisen lassen (beobachtet bei Wall-Wall-Merges mit einer gemeinsamen Hüftkante). Deshalb prüft <see cref='TryMergePair'/> vor dem endgültigen Commit per Probe-<see cref='Stitching.TryStitchAll'/>, ob das gesamte Solid nach dem Austausch weiterhin lückenlos bleibt, und verwirft den Merge sonst vollständig.
" _self

click ConsolidateCoplanarWalls "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/SurfaceMerge.cs?plain=1" " 
<summary> Merged Wall-Wall-Paare derselben Solid-Komponente, wenn beide Vertikalebenen koplanar sind und mindestens zwei Randvertices teilen. Nutzen die bestehenden Fit-/Naht-Pfade von <see cref='TryMergePair'/>; zusaetzlich erlaubt <see cref='JointPlaneContainsSharedSeam'/> bei Wall-Wall gemeinsame Randvertices ohne Fixed-Naht.
" _self

click TrySimplifySolidEdges "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/CollinearCleanup.cs?plain=1" " 
<summary> Vereinfacht alle sicher entfernbaren Zwischenvertices. Nach jedem erfolgreichen Austausch wird der solid-weite Kantenindex neu aufgebaut, weil dadurch unmittelbar weitere Vertices entfernbar werden koennen.
" _self

click TryRecalculateMultiPlanePoints "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healing/CoordinateRepair.cs?plain=1" " 
<summary> Phase 7: bestimmt genau eine bereits auf <see cref='Precision.Decimals'/> gerundete Koordinate fuer jede im Mesh verwendete virtuelle Vertex-ID. <b>Strukturelle Policy (H/V/G):</b> <see cref='SurfaceType.Wall'/> (Vertical) und <see cref='SurfaceType.Ground'/> (Horizontal) werden <b>nie</b> plane-relaxiert und nie als TIN/Dreiecksfragment exportiert — Ziel sind grosse planare Flaechen. Nur Roof/None duerfen als letzter Ausweg gelockert und als <c>TriangulatedSurface</c> exportiert werden. Ablauf: <list type='number'> <item><see cref='BlockPlaneRefit'/>: Blockebenen aus aktuellen Mesh-Search-Punkten.</item> <item><see cref='WallGroundLinking'/>: Extrusion/Traufe pro Fassaden-Gruppe.</item> <item>Baseline/Adjustment: Mehrebenen-Snap; Fit-Walls mit hohem Residuum oder parallel zu einer Extrusion entfallen; fast parallele Verticals werden kompaktiert.</item> <item>Relaxation nur Roof/None, wenn Adjustment scheitert; Wall/Ground unloesbar → Fail.</item> </list>
" _self

click Export "https://github.com/dd-bim/CityGmlHealer/blob/52099c1677001b2abf63c847c077873bdb1fa31d/CityGmlHealer/Healer.cs?plain=1" " 
<summary> Liefert bei Erfolg EIN ODER MEHRERE geheilte <see cref='BuildingPart'/>s -- ein Building kann in mehrere, sich höchstens an einzelnen Kanten berührende Solids zerfallen (z. B. Haupthaus + Anbau, egal ob diese ursprünglich ein oder mehrere BuildingParts waren), siehe <see cref='Healing.Stitching'/>-Typ-Doku und <see cref='Mesh.SurfaceBlock.ComponentId'/>. Bei Misserfolg immer ALLE ursprünglichen BuildingParts des Buildings (unverändert), da eine Building-weite Heilung nur ganz gelingt oder ganz scheitert -- passend zur bereits zuvor geltenden Alles-oder-nichts-Ausgabesemantik in <c>citygml2sqlite/Program.cs</c>.
" _self
```

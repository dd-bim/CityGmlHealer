# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Projektüberblick

CityGmlHealer liest CityGML-Dateien (LOD2-Gebäudemodelle, getestete Versionen 1.0, 2.0 und 3.0), „heilt" fehlerhafte Gebäudegeometrien (Lücken, doppelte Punkte, degenerierte Polygone, nicht-planare Flächen) zu **validen, geschlossenen Solids** und schreibt die Ergebnisse in eine SQLite-Datenbank (`BuildingParts.db` im Eingabeordner). Der Healer heilt **Building-weit**: alle BuildingParts eines Gebäudes gemeinsam in einem Durchlauf (siehe Architekturabschnitt zu `CityGmlHealer`).

Die detaillierte, chronologische Historie aller Fixes, Root-Cause-Analysen und Messläufe steht in
`doc/DevelopmentLog.md`. Dieses Dokument hier beschreibt nur den aktuellen Soll-Zustand der Pipeline
und die noch offenen Punkte.

## Befehle

```powershell
# Build (Solution im neuen .slnx-Format, Plattform ist immer x64)
dotnet build CityGmlHealer.slnx

# Ausführen (CLI-Einstiegspunkt)
dotnet run --project citygml2sqlite -- "C:\gml-data" --decimals=3 --point-threshold=0.1 --plane-threshold=0.01 --functions=1000,1100
```

- Argumente: Ordner mit `*.gml`-Dateien (Pflicht), `--decimals`, `--point-threshold`, `--plane-threshold`, `--functions` (optional; kommagetrennte CityGML-Gebäudefunktions-Codes, z. B. `1000,1100`; wird `--functions` weggelassen, werden alle enthaltenen Gebäude eingelesen und repariert), `--verify` (SQLite-Integrität nach dem Lauf prüfen), `--metrics[=<pfad>]` (Timing-/Allokations-/Workload-Metriken schreiben).
- `--obj` (Default **aus**): schreibt Source-/Healed-Wavefront-OBJ-Analysedateien neben die GML-Eingabe. Ohne dieses Flag entfällt diese Ausgabe auch im Release-Batch (`DDn`) komplett — spürbar schneller bei großen Läufen. `tools/Test-CityGmlHealer.ps1` setzt `--obj` immer, weil es die OBJ-Anzahl gegen die BuildingPart-Anzahl prüft.
- Das Testprojekt `CityGmlHealer.Tests` enthält 35 MSTest-Regressionsprüfungen (Debug und Release, x64).
- Zielframework ist **net10.0** (CityGmlGeometry) bzw. **net10.0-windows** (übrige Projekte, wegen `SQLitePCLRaw.bundle_winsqlite3`). Nur x64.
- Reale Startargumente für das Debugging stehen in `citygml2sqlite/Properties/launchSettings.json` (verweist auf lokale Testdaten unter `E:\Arbeit\...`).

## Architektur

Vier Projekte mit klarer Schichtung (Abhängigkeiten von unten nach oben):

1. **CityGmlGeometry** — geometrische Grundbausteine, keine Abhängigkeiten.
   - `Precision`: zentrales Toleranz-/Rundungsobjekt (decimals, point-/plane-threshold), wird durch die gesamte Pipeline gereicht.
   - `Planes/`: einheitlicher `Plane`-Werttyp, `PlaneFit` und `PlaneKind` für horizontale, vertikale und allgemeine Ebenen.
   - `BitSet`, `VectorExtensions` (u. a. `TryGetRoundedIntersection` für die direkte Integer-Gitter-Rundung bei Kantenschnitten) als Hilfsstrukturen.
   - Nutzt `unsafe` und hat Overflow-Checks (`CheckForOverflowUnderflow`) in Debug **und** Release aktiviert.

2. **CityGmlElements** — CityGML-Domänenmodell und I/O.
   - `Elements/`: `CityGmlFile` → `Building` → `BuildingPart` → `Surface` → `SurfaceGeometry` → `PosList`; `SurfaceType` (Ground/Roof/Wall). Jede `Surface` hält genau **eine** `SurfaceGeometry` (kein Array mehr) mit einem `GeometryType`-Enum (`Polygon` oder `TriangulatedSurface`, offen für spätere Erweiterungen): `Polygon` = klassisches Polygon (Außenring + ggf. Löcher), `TriangulatedSurface` = jede `PosList` ein unabhängiges Dreieck, keine Loch-Hierarchie. `PosList` (bewusst nicht mehr „LinearRing" genannt, da sie auch ein Dreieck sein kann) trägt nur `Quality`; die eigentlichen Punkte liegen wie zuvor in `BuildingPart.Points`. `BuildingPart` referenziert PosList-Punkte über ein zweistufiges CSR-Layout (`SurfacePosListIndices`, `PosListPointIndices`) — die frühere Polygon-Zwischenebene ist entfallen.
   - **Building-weites Koordinatensystem:** `Building` trägt selbst `Anchor`/`Min`/`Max`/`Points`/`BuildingPartPointOffsets`. `Building.Points` ist das EINE physische Backing-Array aller Punkte aller seiner `BuildingPart`s (in Teile-Reihenfolge konkateniert); `BuildingPartPointOffsets` ist der CSR-Bereichsindex, der jedem Teil seinen Abschnitt zuweist. `BuildingPart.Points` ist dadurch kein eigenes Array mehr, sondern `ReadOnlyMemory<Vector256<double>>` — eine kopierfreie Sicht auf genau diesen Abschnitt. Alle Teile eines Buildings teilen so denselben, auf `Precision.Decimals` gerundeten Anchor (`BuildingPart.Anchor == Building.Anchor` für jedes Teil). `ReadCityGml.XmlReader.cs` liest dafür zweistufig: `CreateBuildingPart` liefert zunächst ABSOLUTE (unverschobene) Koordinaten je Teil, `TryReadBuilding` bildet danach die kombinierte BoundingBox über alle Teile, bestimmt den gemeinsamen Anchor und verschiebt/schreibt alle Punkte in einem Rutsch (`ApplyBuildingAnchor`). Diese vier Building-Felder gelten nur für den EINGELESENEN Zustand -- nach dem Healen ersetzt der Aufrufer `BuildingParts` per `with`-Ausdruck, ohne sie nachzuführen. Motivation: Solid-Komponenten verschiedener Input-BuildingParts desselben Gebäudes sind dadurch direkt vergleichbar.
   - `ReadCityGml`: XML-Parsing (LINQ to XML, versionsneutral über lokale Namen; getestete Building-Namespaces: 1.0, 2.0 und 3.0), filtert Gebäude nach Funktionscodes. Liest genau eine Geometrie je Surface (`gml:Polygon` oder best-effort `gml:TriangulatedSurface`); ein zweites Vorkommen wird nicht gelesen, nur als Issue vermerkt.
   - `Quality/`: versionsneutrales, an die CityGML Quality ADE angelehntes Modell aus `QualityResult`, lokalisierten `QualityIssue`s und getrennten `RepairAction`s. `GeometryTargetKind` kennt `SurfaceGeometry` und `PosList` als eigene Zielebenen; `GeometryTarget` entsprechend `GeometryIndex`/`PosListIndex`.
   - `WriteSqlite`: SQLite-Persistenz (Microsoft.Data.Sqlite mit winsqlite3). Dreistufiges Schema `Surfaces` → `SurfaceGeometries` (mit `GeometryTypeId`-Lookup, analog zu `SurfaceTypes`) → `PosLists` — spiegelt das DTO-Modell 1:1, keine eigene `Polygons`-Tabelle mehr. Zusätzlich `QualityIssues`/`RepairActions` (Owner-Referenz + Target + JSON-Parameter) und `Validations` (genau eine Lauf-Metadaten-Zeile, siehe „Fehler- und Qualitätsmodell“).

3. **CityGmlHealer** — der eigentliche Heilungsalgorithmus.
   - `Healer.Heal(...)`: globale Pipeline aus Dedup/Plane-Fit, Surface-Ingest, Stitching, Lochschluss, Surface-Merge, Kollinearbereinigung, Koordinatenreparatur und Export -- **Building-weit**: EIN `SolidMesh` für ALLE BuildingParts eines Buildings zusammen (nicht mehr eines je BuildingPart), aufgebaut aus `Building.Points`/`Building.Anchor`. Die globale 3D-Deduplizierung läuft dadurch über ALLE Punkte aller Teile auf einmal, und die Heilungseinheit ist das **topologische Solid**, nicht der BuildingPart: ein einzelnes fehlerhaftes BuildingPart konnte schon immer aus mehreren Solids bestehen (Stitching/Boundary-Alignment/HoleClosing/Merge dürfen dessen Solid-Komponenten nicht versehentlich verbinden, siehe „Nicht verhandelbare Geometrie-Invarianten" Punkt 10).
     **Ziel: jedes eingelesene BuildingPart soll zu genau einem eigenen Solid heilen** — auch dann, wenn es ein Nachbarteil desselben Buildings echt berührt (z. B. eine gemeinsame Trennwand). Zwei ursprünglich getrennte BuildingParts dürfen vom Stitching nur dann zu einem gemeinsamen Solid zusammengefasst werden, wenn ihre Flächen tatsächlich dasselbe Solid bilden sollen — reine räumliche Berührung allein ist dafür **kein** hinreichender Grund. Das ist aktuell noch nicht in jedem Fall zuverlässig so; siehe „Offene Punkte" unten. Eine bewusste, spätere Vereinigung mehrerer korrekt geheilter, einander berührender Solids zu einem gemeinsamen Solid ist als eigenständige Zukunftserweiterung denkbar, aber vom Kernalgorithmus unabhängig und **nicht** das aktuelle Ziel — Änderungen in diese Richtung nur nach expliziter Rücksprache.
     `SurfaceBlock.SourceSurfaceIndex` ist ein GLOBALER, Building-weiter Flächenindex (`Building.BuildingPartSurfaceOffsets`/`TryResolveSurface` übersetzen zwischen global und (Teil, lokal)). Ein Building heilt als Ganzes oder scheitert als Ganzes -- passend zur Alles-oder-nichts-Ausgabesemantik in `citygml2sqlite/Program.cs`.
   - `Mesh/SolidMesh*`: ein gemeinsames, indexbasiertes Dreiecksnetz für das gesamte Building. Alle Flächen verwenden globale Punktindizes; constrained Delaunay-Operationen arbeiten auf flachen `int`-Arrays mit Ghost-Dreiecken und Integer-Raster.
   - `HealingLog` (je `Heal`-Aufruf) sammelt die tatsächlich ausgeführten Reparaturen für die Heilungsdokumentation; `HealingResult` trägt die Building-weiten Aggregate als `BuildingRepairs` (siehe „Fehler- und Qualitätsmodell“).
   - `Healing/`: getrennte Pipelinephasen -- nur `InitialGeometry` und `SurfaceIngest` sind Building-bewusst (iterieren über alle BuildingParts); `Stitching`, `HoleClosing`, `SurfaceMerge`, `CollinearCleanup`, `CoordinateRepair` arbeiten ausschließlich auf `SolidMesh`. `Export/SurfaceExport` erzeugt je Solid-Komponente ein Ausgabe-BuildingPart; nur wenn Stitching mehrere ursprüngliche BuildingParts tatsächlich zu einer gemeinsamen Solid-Komponente verbunden hat, fasst der Export sie entsprechend zusammen — im Regelfall bleibt jedes Teil sein eigenes Ausgabe-BuildingPart.

4. **citygml2sqlite** — CLI (`Program.cs`): Argument-Parsing, Datei-Schleife, Fortschrittsausgabe, Erfolgs-/Fehlerstatistik.

## Performance-Stil

Der Code ist bewusst auf Performance getrimmt — beim Bearbeiten diesen Stil beibehalten:
- 3D-Punkte sind `Vector256<double>` (x, y, z, w=0), 2D-Punkte `Vector128<double>`; SIMD-Intrinsics statt eigener Vektorklassen. Punkte werden relativ zu einem `Anchor` (Bounding-Box-Mitte) gespeichert.
- Vorab dimensionierte Listen/Arrays, wiederverwendete Cache-Collections als Felder (`_cavityQueue` usw.), `stackalloc`, `ArrayPool`, `Span`/`ReadOnlySpan` in Signaturen.
- Fehlerbehandlung über `bool Try...(..., out ...)`-Muster plus Fehler-Flags, nicht über Exceptions.

## Debug-Ausgaben

- Im DEBUG-Build löscht `Program.Main` beim Start alle `*.obj`/`*.svg` neben der EXE.
- `SolidMesh.WriteObj(...)` und `BuildingPart.WriteObj(...)` schreiben Wavefront-OBJ-Dateien. Im DEBUG-Build sammelt `HealerDiagnostics` Batch-Zähler, die `Program.Main` am Ende ausgibt. Zähler, die inhaltlich einem `HealingLog`-Feld entsprechen (Solids, Boundary-Alignment, Lochschluss-Erfolge, Merges, Kollinear-Entfernung, Koordinatenverschiebung), werden NICHT mehr einzeln in den Heilungsphasen hochgezählt, sondern einmalig in `Program.cs` über `HealerDiagnostics.RecordSuccess(...)` aus dem `HealingResult.Log` jedes erfolgreichen Buildings abgeleitet -- eine Quelle statt zwei parallel mitzählender. Nur echte Fehlschlag-/Interna-Zähler ohne Entsprechung im (erfolgspfad-only) `HealingLog` (CDT-Kantensplits, Fehlschlagzähler, Ebenenlockerung) werden weiterhin direkt an ihrer Ursprungsstelle gezählt.

## Solid-Validierungs-Invarianten

Das Ziel jeder Heilung ist ein **geometrisch valides Solid**. Folgende Bedingungen sind nicht verhandelbar und werden verifiziert und protokolliert.

Invarianten 1, 2, 3 und 5 werden geprüft in `CityGmlHealer/Export/SolidValidation.cs`, eingehängt in
`Healer.Heal` direkt nach erfolgreichem `SurfaceExport`. Der Aufruf läuft in **jeder Konfiguration**
(auch im getrimmten Release/ReadyToRun-Produktionspfad, siehe `doc/PerformanceBaseline.md`) -- ein als
erfolgreich gemeldetes BuildingPart muss auch dort tatsächlich korrekt sein; gemessener Zusatzaufwand
auf `DDn` +4,7 % Laufzeit (siehe `doc/DevelopmentLog.md`). Die `HealerDiagnostics`-Batchzähler bleiben
davon getrennt `#if DEBUG`-only. Ein Verstoß lässt den Heal-Vorgang hart scheitern (`HealingPhase.SolidValidation`,
Gründe `solid-not-watertight`, `solid-orientation-conflict`, `solid-surface-not-planar`,
`solid-components-overlap`) statt nur gezählt zu werden, damit ein als erfolgreich gemeldetes
BuildingPart tatsächlich korrekt ist. Geprüft wird immer das EXPORTIERTE `BuildingPart[]`-Ergebnis,
nicht der interne `SolidMesh`-Zustand, damit auch Export-eigene Fehler (Ring-Sammlung,
Loch-Zuordnung, Dreiecks-Export) erfasst werden. Invariante 4 wird bereits durch `SurfaceExport`
selbst erzwungen.

1. **Water-tight (geschlossene Hülle):** Jede innere Kante des exportierten Solids muss exakt zwei anliegende Flächen besitzen. Offene Randkanten zeigen ein Loch an und machen das Solid ungültig. Implementiert zusammen mit Invariante 2 in EINEM gerichteten Kantendurchlauf über alle Polygon-Ringe und TriangulatedSurface-Dreiecke: jede ungeordnete Kante muss genau zwei gerichtete Vorkommen haben.
2. **Konsistente Orientierung:** Alle Flächennormalen müssen konsistent nach außen zeigen (outward-facing). Verstöße zeigen sich im selben Kantendurchlauf, wenn beide Vorkommen einer Kante in dieselbe statt in entgegengesetzte Richtungen zeigen.
3. **Planarität der Polygon-Surfaces:** Jede Surface mit `SurfaceGeometry.GeometryType == GeometryType.Polygon` muss eben sein. Der maximal zulässige Abstand eines Punktes von der Regressionsebene beträgt `maxRoundingOffset = sqrt(3) / 2 * Precision.DecimalsThreshold`. Surfaces mit `GeometryType.TriangulatedSurface` dürfen je `PosList` (= Dreieck) eine eigene Ebene haben — diese wird bei Bedarf aus den drei Eckpunkten berechnet; dieselbe Ausnahme gilt für dreieckige Polygon-Außenringe ohne Löcher. Die Regressionsebene wird über `PlaneFit.TryGeneral` (Kleinste-Quadrate) bestimmt und per Pattern-Search zur tatsächlich erreichbaren Minimax-Ebene (`SolidValidation.RefineToMinimaxPlane`) verfeinert, da die Toleranz ein Maximalabstand (L∞) ist. Details zur Herleitung in `doc/DevelopmentLog.md`.
4. **Zusammenhängende Surface-Komponenten (Export-Pflicht):** Eine Surface im Ausgabe-BuildingPart darf beim Export **nur aus einer einzigen zusammenhängenden Komponente** bestehen — entweder einem `SurfaceGeometry` mit `GeometryType.Polygon` (ein Außenring + ggf. Löcher) oder einem `SurfaceGeometry` mit `GeometryType.TriangulatedSurface` (alle realen CDT-Dreiecke EINES `SurfaceBlock`s als PosList-Liste, nicht als einzelne Polygone). Sind nach der Heilung mehrere nicht zusammenhängende Komponenten einer semantischen Surface vorhanden (mehrere `SurfaceBlock`s mit demselben `SourceSurfaceIndex`, oder mehrere unabhängige Außenringe innerhalb eines Blocks), **erzeugt `SurfaceExport` eine neue eigenständige Surface je Komponente**. Surface-/Geometrie-ID und Attribute der Ursprungs-Surface werden auf die erste Komponente übertragen; weitere Surfaces erhalten eine abgeleitete Id (siehe „CoordinateRepair und Export"), denselben Typ und **keine** Attribute.
5. **Keine räumliche Überlappung zwischen Solid-Komponenten:** Zerfällt ein eingelesenes BuildingPart in mehrere getrennte Solid-Komponenten, **dürfen sich diese räumlich nicht überlappen**. Zwei Solids dürfen sich Randflächen (gemeinsame Grenzflächen) teilen, aber kein Volumen des einen darf im Inneren des anderen liegen. Ein billiger Bounding-Box-Vorfilter (`SolidValidation.BoundsOverlap`, inklusiv -- reine Berührung zählt als Überlappung und wird nicht vorab verworfen) überspringt räumlich disjunkte Teile-Paare, bevor der teure exakte Test überhaupt anläuft; auf `DDn` spart das ~13 % Gesamtlaufzeit, da die meisten Teile-Paare eines Buildings gar nicht in Kontakt stehen. Für verbleibende, sich berührende Paare werden Testpunkte je Solid (Flächenschwerpunkte; Polygon-Außenringe per Ohrabschneiden trianguliert, Löcher ignoriert -- reine Auswahl von Testpunkten, keine Genauigkeitsfrage) per Ray-Casting-Parität gegen alle Dreiecke des jeweils anderen Solids geprüft. Da alle Koordinaten nach `CoordinateRepair` exakt auf dem `Precision.Decimals`-Raster liegen, läuft der Containment-Test vollständig in exakter `Int128`-Ganzzahlarithmetik: jede Orientierungs-Determinante ist entweder exakt 0 (echte Entartung -- Strahl trifft Kante/Ecke exakt) oder eindeutig positiv/negativ, kein "nahe Null"-Rauschen. Entartungen werden eindeutig erkannt statt erraten: die erste von acht fest verdrahteten Kandidatenrichtungen, die für KEIN Dreieck exakt entartet, liefert das Ergebnis (Fallback-Kette, kein Mehrheitsvotum). Ein erkannter Overlap wird zusätzlich automatisch klassifiziert (siehe „Fehler- und Qualitätsmodell"). Herleitung und Historie (frühere `double`-Konsens-Heuristik, Y-Flip-Bugfund im Ohrabschneiden) in `doc/DevelopmentLog.md`.

## Verbindliche Pipeline (`Healer.Heal`)

Die Reihenfolge ist fachlich gesetzt:

1. `InitialGeometry`: globale 3D-Deduplizierung und Plane-Fit. Eine als `Roof` getaggte, aber tatsächlich vertikale Fläche wird hier zu `Wall` umklassifiziert (physikalisch kann ein Dach nicht senkrecht sein) -- siehe „Roof-Umklassifizierung" unten.
2. `SurfaceIngest`: unabhängige CDT jeder Surface mit gerichteter Winding-Klassifikation.
3. `StitchingAndBoundaryAlignment`: Solid-Komponenten, Orientierung und kollineare Randsegmentierungen bestimmen. Derselbe Guard-Loop ruft danach `CoplanarUnion` auf (siehe eigener Abschnitt unten), die vollständig enthaltene Duplikat-Flächen entfernt und echt überlappende koplanare Flächenpaare paarweise winding-vereinigt.
4. `HoleClosing`: verbleibende echte Löcher schließen, planar als Surface oder nicht-planar über Ear-Clipping-Dreiecke.
5. `Restitching`: nur nach tatsächlich erzeugten Lochflächen; derselbe `CoplanarUnion`-Aufruf läuft hier erneut (deckt u. a. Überdeckung zwischen einer echten Fläche und ihrem eigenen frisch erzeugten Lochschluss-Patch ab), danach höchstens EIN erneuter `HoleClosing`-Versuch (nicht je Guard-Iteration, siehe `CoplanarUnion`-Abschnitt).
6. `SurfaceMerge`: direkt benachbarte kompatible Surfaces prüfen und vollständig neu triangulieren.
7. `CollinearCleanup`: entbehrliche Solidkanten-Vertices entfernen und betroffene Surfaces transaktional neu triangulieren.
8. `CoordinateRepair`: je virtueller Vertex-ID genau eine gerundete Endkoordinate; bei Konflikten zuerst **topologie-feste Ausgleichung** mit semantischen `PlaneKind`s (Horizontal/Vertical/General), erst danach optionale Ebenenlockerung.
9. `SurfaceExport`: nach Solid-Komponenten gruppierte BuildingParts erzeugen; dabei Zusammenhang je Surface prüfen und bei Bedarf neue Surfaces anlegen (s. Solid-Validierungs-Invariante 4).

Ein früherer separater `OverlapResolution`-Schritt ist nicht wieder einzuführen. Überlappungen und Orientierungsfehler innerhalb einer Surface sind Aufgabe der initialen Winding-CDT; Überlappungen beim Merge werden ebenfalls durch die Winding-Union behandelt.

## Winding- und Surface-Semantik

- Die CDT-Klassifikation verwendet ausschließlich gerichtete Constraint-Kanten. Von Ghost-Dreiecken mit Winding 0 aus wird über das Netz propagiert; alle realen Dreiecke mit `W != 0` bleiben erhalten.
- Dadurch sind XML-Ringrollen, umgedrehte Ringe, Selbstüberschneidungen und überlagerte Bereiche keine Vorbedingung der Klassifikation. Der Test `SurfaceIngestTests.WindingClassificationUsesDirectedRingsInsteadOfXmlHierarchy` sichert dies ab.
- Mehrere nicht zusammenhängende Winding-Komponenten derselben Eingabe-Surface werden intern in getrennte `SurfaceBlock`s zerlegt. Das ist für ComponentId und Flip-Parität notwendig.
- Intern werden diese Blöcke für Stitching und Merge als eigenständige Einheiten behandelt. Beim Export gilt jedoch Solid-Validierungs-Invariante 4: jede Ausgabe-Surface darf nur eine zusammenhängende Komponente enthalten — nicht zusammenhängende Blöcke führen zu neuen eigenständigen Surfaces.
- Der Reader erzwingt bereits beim Import genau eine Geometrie je Surface (reale Daten enthalten nie mehr als ein Polygon pro Surface; ein zweites `gml:Polygon`/`gml:TriangulatedSurface` wird nicht gelesen, sondern nur als `SurfaceMultipleGeometriesIgnored`-Issue vermerkt). Das interne Mesh-Modell bleibt trotzdem allgemeiner (mehrere `SurfaceBlock`s je `SourceSurfaceIndex`), damit Reparatur und Dreieckszerlegung keine Attribute verlieren.

## Roof-Umklassifizierung

Eine als `Roof` getaggte, aber tatsächlich vertikale Fläche ist eine Fehlkategorisierung in den
Rohdaten -- physikalisch kann ein Dach nicht senkrecht sein. `InitialGeometry.TryFitPlane`
klassifiziert eine solche Fläche zu `Wall` um (`RE_S_SURFACE_TYPE_RECLASSIFIED`). `Ground` braucht
keine analoge Prüfung: `PlaneFit.TryHorizontal` schließt eine tatsächlich vertikale Fläche bereits
strukturell aus (kein horizontaler Fit möglich).

Dreistufig, um Fehlklassifizierungen bei geometrisch mehrdeutigen (z. B. sehr schmalen) Flächen zu
vermeiden ("im Zweifel Roof" -- Nutzer-Vorgabe):

1. Grober Vorfilter (`|Normal[2]| < 0,5` der freien `TryGeneral`-Ebene) -- bewusst großzügig, darf
   keine echten Fälle ausschließen, entscheidet nichts verbindlich.
2. `PlaneFit.TryVertical` muss erfolgreich sein (reguläre `PlaneThreshold`/`maxOutliers`-Toleranz).
3. **Plausibilitätsprüfung** (`VerticalFitIsCredible`): der maximale Punktabstand der erzwungenen
   Vertikalebene darf den maximalen Punktabstand der freien Ebene höchstens um den Faktor 10
   überschreiten. Notwendig, weil weder Schritt 2 allein noch ein reiner Absolutvergleich gegen
   `PlaneThreshold` ausreicht: Wurde untersucht an zwei realen `DDn`-Gegenbeispielen
   (`Face_00016TN_0_4`/`Face_0002Y9S_0_52`), die `TryVertical` fälschlich bestätigte (einmal durch
   TryVerticals eigene Outlier-Toleranz maskiert, 260 mm tatsächlicher Abstand am verworfenen Punkt;
   einmal mit 15,7 mm sogar formal unter `PlaneThreshold`=20 mm) -- die freie Ebene passte in beiden
   Fällen praktisch perfekt (0,29 mm bzw. 0,11 mm Fehler), die erzwungene Vertikalebene um das
   912-Fache bzw. 146-Fache schlechter. Bei einer echten (nur fehlgetaggten) vertikalen Fläche
   passen freie und erzwungene Ebene dagegen nahezu gleich gut. Auf vollem `DDn` sinkt die Zahl
   tatsächlich umklassifizierter Flächen dadurch von 607 (ohne Plausibilitätsprüfung, verursachte
   netto +20 neue Fehlschläge) auf 1 (Nullregression, siehe `doc/DevelopmentLog.md`).

**Bewusst NICHT umgesetzt:** eine analoge "Roof wird nie gespiegelt"-Regel in `Stitching`
(`PropagateOrientation`), obwohl sie ursprünglich naheliegend schien (jede echte Roof-Fläche müsste
nach der Umklassifizierung eindeutig orientiert sein, genau wie Ground). `PlaneFit.CanonicalizeGeneral`
bleibt dabei unverändert bestehen (sie ist für alle anderen `General`-Flächen weiterhin sinnvoll,
reine Vorzeichen-Stabilität gegen 180°-Sprünge) -- nur die Idee, ihr Z≥0-Ergebnis für `Roof` zusätzlich
in `Stitching` als bindend/nie-spiegelbar zu behandeln, wurde verworfen. Herleitung, warum das keine
tragfähige Regel ist:

- `CanonicalizeGeneral` erzwingt für JEDE `Roof`-Fläche deterministisch `Normal[2] ≥ 0` (reine
  Vorzeichen-Stabilität, siehe Code-Kommentar "verhindert 180-Grad-Sprünge bei minimalen
  Eingabeänderungen") -- das hat nichts mit "zeigt physikalisch nach außen" zu tun.
- Empirisch bestätigt (Analyzer-Probe `PROBE_WINDING`, ein einfaches Quadrat einmal vorwärts, einmal
  rückwärts kodiert, identische Ziel-Ebene): `SurfaceIngest`s Winding-CDT korrigiert die
  Dreieckswicklung bereits selbst passend zur (beliebig kanonisierten) Ebene -- beide Kodierungen
  ergaben exportierte Dreiecke mit identischer Normalenrichtung. Ein "Bug in der Winding-Zahl" scheidet
  damit aus; die 2D-CDT-Klassifikation ist nachweislich bereits korrekt implementiert.
- Ein TestKlein-Gegenbeispiel (`DESNALK0pF001gp9`, Konflikt `Face_00043SL_0_14<->Face_00043SL_0_30`)
  zeigt trotzdem einen legitimen Flip-Bedarf: die betroffene Dachfläche ist eindeutig horizontal
  (Shoelace-Windung der Rohdaten UND `CanonicalizeGeneral` ergeben übereinstimmend Z>0), brauchte aber
  einen Flip, um einen an anderer Stelle der Nachbarkette liegenden Paritätswiderspruch aufzulösen --
  von `SolidValidation` unabhängig als vollständig gültig bestätigt (kein `phase=SolidValidation`-
  Fehler). Da im unveränderten Lauf kein Konflikt aufgezeichnet wurde, ist diese Flip-Zuweisung bei
  festem Ground-Anker eindeutig, nicht nur eine von mehreren möglichen BFS-Auflösungen.
- Vollständige DDn-Messung (82.937 Buildings) einer "Roof nie spiegelbar"-Sperre: **12 Buildings neu
  kaputt, 0 neu geheilt** -- ausschließlich Schaden, kein einziger Vorteil im gesamten Datensatz
  (Diff der exakten `IsValid=0`-Gebäudelisten vor/nach).
- **Warum der erhoffte Nutzen (Dachgauben/Schornsteine als eigene Solid-Komponente ohne Ground)
  ausbleibt:** Stichprobenanalyse von drei realen `embedded-appendage`-Fällen (TestKlein
  `DESNALK0pF001gmt` + zwei DDn-Gebäude) zeigt: der Anbau (Schornstein/Turmaufsatz) hat in JEDEM
  untersuchten Fall eine EIGENE `GroundSurface`, exakt auf derselben Höhe wie das Hauptgebäude -- der
  bereits dokumentierte Fehlertyp "fälschlich vom Erdgeschoss statt ab Dachhöhe modelliert" bedeutet
  konkret: der Anbau hat gar keine schwebende, nur über eine Roof-Wurzel verankerbare Komponente,
  sondern ist strukturell immer "bodenständig" (fehlerhaft bis auf Bodenhöhe verlängert) modelliert.
  Die bereits bestehende Ground-Verankerung (Staffel a der Wurzelwahl) greift deshalb schon heute
  zuverlässig; eine zusätzliche Roof-Sperre hätte für dieses Muster nichts beizutragen. Der Fall
  "Komponente ganz ohne Ground, nur über eine Roof-Wurzel verankerbar" (z. B. eine reine Dachgaube
  ohne eigenen Boden) kommt in den geprüften Stichproben nicht vor.

Die bisherige, vorsichtigere Regel (nur die gewählte Wurzel-Roof-Fläche ist geschützt, andere
Roof-Flächen derselben Komponente dürfen weiterhin gespiegelt werden) bleibt deshalb unverändert
bestehen.

## Boundary-Alignment und virtuelle Aliase

Kollineare Teilungen wie `A-C` gegenüber `A-B-C` werden nicht mehr durch eine Folge voneinander abhängiger lokaler Kantensplits repariert. Stattdessen werden alle neuen Randconstraints gesammelt, die betroffenen Surfaces vollständig als temporäre CDT neu aufgebaut und erst gemeinsam committed.

Ein besonderer Reparaturfall bleibt zulässig: Zwei global zunächst unterschiedliche virtuelle IDs können nach Projektion auf eine betroffene Surface denselben `decimals`-Rasterpunkt belegen. Dann dürfen ihre virtuellen Identitäten topologisch vereinigt werden, aber nur wenn:

- die Kollision beim validierten Boundary-Alignment entstanden ist,
- alle Surfaces, in denen die Vereinigung ein Dreieck oder einen Ring kollabieren könnte, zuvor neu trianguliert oder als vollständig degenerierter Patch entfernt wurden,
- die Aliasmenge gemeinsam validiert und transaktional angewendet wird,
- jede Surface ihre eigene Originalkoordinate über `OriginalPointOfVertex` behält.

Das ist keine zweite allgemeine Punktdeduplizierung und erzeugt keine neue Koordinate. Es ist eine gezielte topologische Heilung bereits erkannter Solid-Randbeziehungen.

## Stitching und Orientierung

- Kanten werden nach ungeordneten globalen Vertex-Paaren gruppiert.
- **Kanten-Eigentümer-Auflösung (`Stitching.TryResolveGroupPairing`):** Eine geometrische Kante mit mehr als zwei Eigentümern -- oder einem von `CanPair` abgelehnten Zweierpaar -- wird PRO KANTE per Perfect-Matching aufgelöst (kein Union-Find). Grund: eine je Solid komplett duplizierte Trennwand (Party-Wall, siehe unten) ist an JEDER ihrer eigenen Randkanten ambig, hat also keinen "sicheren" unzweideutigen Anker, über den sich vorab eine Komponente bilden ließe. Tie-Break-Kriterium ist die Herkunft (`SurfaceBlock.OriginBuildingPartIndex`, gesetzt in `SurfaceIngest`): Kandidatenpaare aus DEMSELBEN ursprünglichen BuildingPart werden bevorzugt gepaart, da eine Fläche innerhalb ihres eigenen BuildingParts so gut wie immer korrekt gegen ihre eigenen Nachbarn modelliert ist -- eine reine Herkunfts-, keine Orientierungsaussage (Input-Orientierung von Wall/Roof ist unzuverlässig und darf nicht als Eingangssignal dienen) und KEINE Aussage über Solid-Zugehörigkeit (die bleibt Ergebnis der BFS-Paritätspropagation).
- **Party-Wall-Fall:** Zwei sich berührende, aber TOPOLOGISCH GETRENNTE Solids (z. B. Haupthaus+Anbau oder zwei BuildingParts mit gemeinsamer Trennwand) modellieren ihre gemeinsame Grenzfläche in LOD2-Daten oft als je EIGENE, vollständige Flächenkopie. Nach der Building-weiten 3D-Dedup liegen beide Kopien auf identischen Vertex-IDs; `CanPair` erkennt die Deckungsgleichheit korrekt und lehnt eine direkte Paarung ab. Eine abgelehnte Kante wird als echte Randkante behandelt (Loch-Kandidat, an `HoleClosing` delegiert) statt zu verschwinden -- so bleiben beide Solids korrekt getrennt, statt fälschlich zu einem einzigen zu verschmelzen. Abgesichert durch zwei Regressionstests in `MultiSolidBuildingTests.cs`.
- Ground-Surfaces sind die bevorzugten Orientierungswurzeln und dürfen nicht gespiegelt werden.
- Komponenten ohne Ground werden an einem eindeutig aufwärts orientierten Roof verankert. Andere Roof-Surfaces derselben Komponente dürfen durch die Parität dennoch gespiegelt werden.
- Ringnavigation erfolgt über die Real/Ghost-Topologie, nicht über ein globales `Origin -> Halfedge`-Dictionary. Dadurch dürfen mehrere Ringe denselben Vertex berühren.
- Ein Loch in einem Polygon ist im Sinne des Solids ebenfalls ein Rand -- ein Loch-Rand (Interior-Ring), ein Außenrand (Exterior-Ring) derselben Fläche, ein Selbstberührungspunkt EINES Rings (derselbe Ring besucht denselben Vertex zweimal) und die Berührung zweier VERSCHIEDENER Blöcke an einem gemeinsamen Vertex sind konzeptionell derselbe Fall: mehrere Randdurchgänge an einem Vertex, die die Ghost-Fächer-Navigation auseinanderhalten muss.
- **Widersprüchliche Orientierung (`orientation-conflict`):** Ein Paritätswiderspruch ist ein echter ungerader Zyklus im Constraint-Graphen und mathematisch nie durch Wurzelwahl oder Traversierungsreihenfolge auflösbar. `PropagateOrientation` bricht deshalb nicht beim ersten Fund ab, sondern sammelt ALLE widersprüchlichen Flächenpaare einer Komponente und meldet ihre `GmlId`s über `QualityParameter("conflicts", ...)`. Das verbessert nur die Diagnose; eine automatische Auflösung wird bewusst nicht versucht, siehe „Offene Punkte".

## Merge-Bedingungen

- Es werden nur direkt benachbarte Surfaces geprüft; die alte fehleranfällige geometrische Vorfilterung bleibt entfernt.
- Reguläre Merges sind nur zwischen gleichen Surface-Typen erlaubt. Synthetische Lochflächen mit `SurfaceType.None` dürfen in einen semantischen Nachbarn eingehen und selbst entfallen.
- Attribute werden derzeit fachlich ignoriert. Bei zwei Original-Surfaces bleibt deterministisch die frühere `SourceSurfaceIndex`-Surface mit ID und Attributen erhalten.
- Joint-Fit mit `PlaneThreshold` und Outlier-Grenze je `PlaneFitGroup` (`MaxPlaneOutlierRatio`, Default 1/3) für echte Mess-Outlier auf ansonsten koplanaren Flächen.
- **Naht-Pflicht auf der Joint-Ebene** (`JointPlaneContainsSharedSeam`): die Endpunkte jeder gemeinsamen Fixed-Naht müssen innerhalb von `PlaneThreshold` auf der Joint-Ebene liegen. Verhindert Firstdach-Falschmerges (DESNALK0pF001iSj: Outlier-Budget verwirft den First und passt eine Trauf-Ebene — die Firstnaht liegt dann Meter daneben). Kein reiner Dieder-/Normalen-Test (bei Slivern unzuverlässig).
- Für eine dreieckige Teil-Surface (genau 3 Fit-Punkte) sind keine Plane-Fit-Outlier zulässig (`TryGrouped`).
- Nach erfolgreichem Merge entfallen Naht und alte innere Triangulation vollständig. Die Union wird aus allen gerichteten Randconstraints per Winding neu trianguliert.
- Vertices dürfen durch den Merge entfallen, die Originalpunktquelle selbst jedoch nicht.

## CoplanarUnion (paarweise Überlappungs-Vereinigung)

Ergänzt `SurfaceMerge` (reiner Zwei-Flächen-Fall über eine bereits gepaarte, gemeinsame Kante) um genau
EIN weiteres Szenario: zwei koplanare Flächen derselben Solid-Komponente, die sich GEOMETRISCH ECHT
ÜBERLAPPEN (nicht nur zufällig auf derselben Ebene liegen) und deshalb nie ein sauberes Kantenpaar
bilden konnten (`Stitching.CanPair` lehnt Deckungsgleichheit korrekt ab). Läuft in `Healer.cs`s
Guard-Loops für `StitchingAndBoundaryAlignment` und `Restitching`, jeweils nur für Blöcke mit
mindestens einer offenen Halbkante.

- **Bewusst eng gefasst, ausschließlich paarweise** (Nutzer-Vorgabe nach DDn-Root-Cause-Analyse, siehe
  unten): nie mehr als zwei Flächen auf einmal, nur bei nachgewiesener echter Überlappung
  (`RingsOverlap`: Kantenkreuzung oder Eckpunkt-Enthaltung der projizierten Außenränder) oder
  vollständiger Enthaltung (`IsContainedIn`, Doppelpräzisions-Gate). Eine vollständig enthaltene
  Fläche wird wie ein Duplikat entfernt (deterministischer Tie-Break wie `SurfaceMerge.SelectSurvivor`
  bei gegenseitiger Enthaltung); eine echt überlappende wird per Winding-Vereinigung (wie
  `SurfaceMerge.TryBuildUnionSurfaceData`) zusammengeführt.
- **Kein Fehlschlagpfad, kein Alles-oder-nichts:** scheitert ein Paar, wird NUR dieses Paar
  unverändert übersprungen (vollständiger Rollback) -- seine offenen Kanten bleiben offen und fallen
  wie ohne diese Klasse an `HoleClosing`/`open-boundaries-remain`, statt die gesamte Building-Heilung
  zu verwerfen.
- **Vollständiger Rollback bei Fehlschlag (auch der Original-Blöcke):** vor jedem Versuch werden die
  eigenen Randdaten BEIDER Kandidatenblöcke gesichert und ihre Original-Dreiecke VORAB gelöscht (nicht
  erst bei Erfolg) -- sonst könnte die constrained CDT-Einfügung der neuen Union-Fläche einen
  Steiner-Punkt auf eine Kante der noch bestehenden Original-Dreiecke setzen und sie dauerhaft
  aufspalten, was ein bloßes Löschen der neuen Fläche bei einem Fehlschlag nicht rückgängig machen
  würde (stille Korruption). Scheitert der Versuch, werden beide Blöcke aus den gesicherten Daten neu
  eingefügt (`RestoreOriginalBlocks`).
- **Aufrufer muss `openHalfEdges` nach JEDEM Versuch neu abfragen, nicht nur bei Erfolg:** selbst ein
  sauber zurückgerollter Fehlschlag verschiebt Dreiecks-Slot-Nummern über den gemeinsamen, mesh-weiten
  Wiederverwendungs-Pool (`SolidMesh.AllocateTriangle`s `_deletedTriangles`-Pool), wodurch zuvor
  berechnete Halbkanten-Indizes auf inzwischen freigegebene/wiederverwendete Slots zeigen können,
  OBWOHL logisch nichts geändert wurde. `Healer.cs` unterscheidet deshalb `changed` (mindestens ein
  Paar wurde ERFOLGREICH verändert -- Guard-Schleife soll weiterlaufen) von `meshTouched` (irgendein
  Versuch wurde unternommen, egal ob erfolgreich -- `openHalfEdges` muss neu abgefragt werden). Ein
  UNNÖTIGER erneuter `Stitching.TryStitchAll`-Aufruf auf einem tatsächlich unveränderten Mesh erwies
  sich dabei selbst als verhaltensändernd (ein Gebäude ohne jeden Union-Versuch zeigte trotzdem eine
  Regression) -- deshalb wird `meshTouched` strikt nur bei einem tatsächlichen Versuch gesetzt.
- **Historie (volle Herleitung mit allen DDn-Zahlen in `doc/DevelopmentLog.md`):** eine erste, breitere
  Fassung (alle koplanaren, typkompatiblen Blöcke mit offener Halbkante wurden zu EINER Gruppe
  zusammengefasst, unabhängig von tatsächlicher Berührung) plus „ganzes Building scheitert bei
  Fehlschlag" erwies sich auf vollem DDn als massiv netto schädlich (+509 bis +532 Buildings). Root
  Causes (der Reihe nach gefunden und behoben): (1) zu breite Gruppierung ohne Überlappungsprüfung →
  auf paarweise + `RingsOverlap` umgestellt; (2) unvollständiges Rollback (Steiner-Split-Korruption an
  Original-Blöcken, siehe oben) → Original-Blöcke werden jetzt vorab gesichert und bei Bedarf
  wiederhergestellt; (3) veraltete `openHalfEdges` nach einem (auch fehlgeschlagenen) Versuch →
  `meshTouched`-Signal eingeführt. Endergebnis auf vollem DDn (141.622 Buildings, kein
  `--functions`-Filter): **netto +6 gegenüber der Baseline ohne CoplanarUnion** (8 neu kaputt, 2 neu
  geheilt) -- die verbleibenden Fälle sind nachvollziehbare, sauber behandelte
  `coplanar-union-restitch-failed`/`open-boundaries-remain`-Grenzfälle (typischerweise eine reale
  Fläche, die mit einem synthetischen `HoleClosing`-Patch überlappt, dessen Vereinigung an der
  Restitch-Verifikation scheitert).

## CoordinateRepair und Export

- Am Ende existiert genau eine Endkoordinate je verwendeter virtueller Vertex-ID.
- Endkoordinaten liegen bereits auf dem durch `Precision.Decimals` festgelegten Raster.
- **Baseline:** Ebenen-Slabs + Raster; Toleranz mindestens Export-Planaritaet (sqrt(3)/2 * decimals).
- **Adjustment:** Soft-LS + Gitter-Nachbarschaft, topologie-fest. PlaneKind steuert Projektionsstil/Gewichte; Fit-Normal/D bleiben die Zwangsgleichungen.
- **Wall–Ground-Extrusion:** \WallGroundLinking\ verknuepft Walls mit der laengsten gemeinsamen Fixed-Kante zur Ground. CR nutzt die vertikale Extrusionsebene (hohes Gewicht); Roof-Gewicht niedrig (DOM).
- **Wall–Roof-Traufe:** gemeinsame Fixed-Kante Wall/Roof mit |Δz| klein → horizontale Traufe; Z nur als weicher Prior fuer Trauf-Vertices (nicht fuer Giebel). Giebelkanten (schraeg) werden nicht verlinkt.
- **Relaxation nur Roof/None** (nie Wall/Ground). Gelockerte Roof/None optional als TIN. Wall/Ground unloesbar = coordinate-repair-failed.
- Eine gelockerte nicht-dreieckige Roof/None-Surface wird als **eine** `SurfaceGeometry` mit `GeometryType.TriangulatedSurface` exportiert (eine `PosList` je reales CDT-Dreieck desselben Blocks — spart Ausgabegröße; semantische Markierung „nicht mehr planar garantiert“ in der DB). Surface-ID, Typ und Attribute bleiben erhalten.
- **Wall und Ground: nie plane-relax, nie TIN, nie Dreiecksfragment-Export** (grosse planare H/V-Flaechen). Export bricht ab, falls ExportAsTriangles an Wall/Ground gesetzt waere.
- Ein solches Dreieck wird anhand seiner echten 3D-Fläche validiert. Die gelockerte alte Surface-Ebene darf nicht erneut als Planaritätsbedingung missbraucht werden; sie dient nur noch als Orientierungshinweis.
- In SQLite darf ein Building nur dann valid sein, wenn alle seine BuildingParts vollständig aus validen Solids bestehen. Bei einem Fehler wird der Pfad bis zur Fehlerquelle invalid geschrieben; valide Nebenpfade des invaliden Buildings dürfen entfallen.
- **Gml-Id-Schema neu erzeugter Elemente:** Ids folgen dem Schema `{BuildingGmlId}_{PartIndex}_Part` (BuildingParts), `{BuildingGmlId}_{PartIndex}_{SurfaceIndex}_Face` (Surfaces), `..._Poly`/`..._TIN` (Geometrie) -- aber **ausdrücklich nur für tatsächlich neu erzeugte Elemente**. Ein Element, das 1:1 unverändert einem Original-Element entspricht, behält dessen Original-Id. "Neu" heißt konkret: (a) eine BuildingPart-Komponente, die entweder mehrere Original-BuildingParts umfasst oder bei der das zugehörige Original-Teil selbst in mehrere Solids zerfallen ist; (b) jede Surface-Komponente ab der zweiten einer Ursprungs-Surface; (c) jede synthetische Lochfläche ohne Ursprungs-Surface; (d) bei einer gelockerten, als Dreiecke exportierten Fläche IMMER die Geometrie-Id (nicht die Surface-Id).

## Importbedingungen

- CityGML-Versionsnummern sind für den Domänenpfad nicht fachlich relevant; der Reader arbeitet soweit möglich über lokale Namen und unterstützt die getesteten Building-Namespaces 1.0, 2.0 und 3.0.
- Bei einer toleranznahen Ringabschlusskoordinate wird nur die letzte Wiederholung entfernt. Die erste Originalkoordinate wird niemals mit ihr gemittelt.
- Die BoundingBox wird danach aus den tatsächlich gespeicherten Punkten neu berechnet, damit die verworfene Schlusskoordinate weder Anchor noch lokale Systeme beeinflusst.

## Fehler- und Qualitätsmodell

- Fehlerpfade verwenden `Try...(..., out ...)` und strukturierte Gründe statt Exceptions als regulären Kontrollfluss.
- Healing-Ergebnisse enthalten Phase, Grund, Geometrieziel und Parameter. Stitching, Boundary-Alignment und SurfaceExport geben bereits granulare interne Fehlerursachen aus.
- **Standardisierte Quality ADE-/val3dity-Fehlercodes:** Bei Healing-Fehlschlägen mit standardisierter Entsprechung emittiert die Pipeline ZUSÄTZLICH zum generischen `GE_BP_HEALING_FAILED`-Wrapper (dessen `reason`-Parameter für Konsole/Metrics maßgeblich bleibt) ein zweites, maschinell klassifizierbares Issue mit ADE-Code und fallspezifischen Parametern: `GE_S_NOT_CLOSED` (302, mit Kantenkoordinaten), `GE_S_NON_MANIFOLD_EDGE` (303, Kante mit >2 Flächen -- wird von der Watertight-Prüfung automatisch von einer echten offenen Kante unterschieden), `GE_S_POLYGON_WRONG_ORIENTATION` (307, mit den `GmlId`s der widersprüchlichen Flächenpaare), `GE_P_NON_PLANAR_POLYGON_DISTANCE_PLANE` (203, mit `distance`/`maxDistance`) und `GE_SO_BUILDINGPARTS_OVERLAP` (601). Overlap-Issues tragen eine **automatische Musterklassifikation** (`pattern`-Parameter): `embedded-appendage` (Grundriss vollständig im anderen Teil UND gleiche Sockelhöhe -- das Schornstein-Muster, perspektivisch per Solid-Vereinigung heilbar), `contained-overlap` (Grundriss enthalten, Sockel abweichend) oder `partial-overlap`; dazu `containedPart`/`otherPart`/`baseHeightDelta`. Grundriss-Containment wird bewusst BEIDSEITIG geprüft, da beim Schornstein-Muster typischerweise ein Dach-Schwerpunkt des TRÄGERS im Schornstein-Volumen liegt, nicht umgekehrt. Auch die Ring-Import-Codes folgen den ADE-Namen (`GE_R_TOO_FEW_POINTS`, `GE_R_NOT_CLOSED`).
- **Lauf-Metadaten:** Jede Datenbank trägt genau EINE `Validations`-Zeile (das ADE-„Validation"-Objekt): Tool, Version, Build-Konfiguration, ISO-8601-Zeitstempel, `Decimals`/`PointThreshold`/`PlaneThreshold`, Funktionsfilter (`NULL` = alle Gebäude) und Eingabeordner. Geschrieben von `WriteSqlite.WriteValidationMetadata` direkt nach der DB-Erzeugung; `ValidateSqlite` (`--verify`) erzwingt ihre Existenz als eigene Invariante (`MissingValidationMetadata`) -- ohne die Toleranzen des Laufs sind archivierte Quality-Ergebnisse nicht interpretierbar.
- **Heilungsdokumentation auf dem Erfolgspfad:** Ein `HealingLog` je `Healer.Heal`-Aufruf sammelt die tatsächlich ausgeführten Reparaturen (läuft in jeder Konfiguration; die DEBUG-only `HealerDiagnostics`-Batchzähler bleiben daneben bestehen, werden aber NICHT mehr eigenständig hochgezählt -- `HealerDiagnostics.RecordSuccess(...)` leitet sie aus demselben `HealingLog` ab, siehe „Debug-Ausgaben"). Granularitätsregel: **surface-identitätsrelevante Ereignisse** als einzelne `RepairAction`s direkt an der betroffenen Ausgabe-Surface (`RE_S_MERGED` mit den aufgegangenen Flächen -- transitiv über Kettenmerges aufgelöst, `RE_S_PLANE_RELAXED` mit `exportedAsTriangles` -- fachlich wichtig, die Fläche ist danach nicht mehr als planar garantiert, `RE_S_SPLIT_COMPONENT`, `RE_S_HOLE_FILLED` mit `method=plane|ear-clip`); **Massenoperationen** nur Building-weit aggregiert in `HealingResult.BuildingRepairs` (`RE_B_POINTS_DEDUPLICATED` -- zählt NUR Vertices, deren Mitgliedspunkte echten Abstand > 0 hatten, also geschlossene Lücken, keine bitidentischen Ring-Eckduplikate; die zugrundeliegende Distanz-/Zählstatistik kommt direkt aus `VertexMap.GapVertexCount`/`MaxGapDistance` -- ein Nebenprodukt der ohnehin in `Deduplication.TryCreateMapping` stattfindenden Clusterbildung, keine zweite Neuberechnung; `RE_B_BOUNDARY_ALIGNED`, `RE_B_HOLES_FILLED`, `RE_B_EDGES_SIMPLIFIED`, `RE_B_COORDINATES_SNAPPED` mit `maxShift`), von `Program.cs` vor dem Schreiben an die Building-Quality gehängt. Eine bereits saubere Eingabe erzeugt KEINE Reparaturen (kein Grundrauschen, per Test abgesichert). Der generische `RE_BP_SURFACES_CHANGED`-Marker je Ausgabe-Teil bleibt aus Kompatibilität bestehen.
- **`Log`-Textspalten (Surfaces/SurfaceGeometries/PosLists/BuildingParts):** enthalten nur noch `QualityResult.ToShortLogString()` -- eine reine, kommagetrennte Liste der Code-Bezeichnungen (z. B. `RE_S_MERGED, RE_S_PLANE_RELAXED`), OHNE Severity/Stage/Target/Parameter-Rendering. Die vollständigen Angaben stehen bereits strukturiert in `QualityIssues`/`RepairActions`; die Kurzfassung dient nur dem schnellen visuellen Überblick beim Durchsehen einzelner Zeilen, nicht der Analyse. `Buildings.Log`/`CityGmlFiles.Log` sind eigene, davon unabhängige Freitextfelder (Batch-/Datei-Fehlermeldungen) und bleiben ausführlich. `ToLogString()` (voller Text) bleibt für Konsolenausgabe und Tests bestehen.

## TestFehler — kuratierter Analyse-Datensatz für offene Fehlerursachen

`E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestFehler\TestFehler.gml` enthält reale, aus `DDn`
extrahierte Gebäude, die dort beim Heilen fehlschlagen — je bekannter `(Phase, Reason)`-Kombination
mindestens ein Beispiel. **Erster Anlaufpunkt für Analyse und gezielte Tests neuer Heilungslogik**,
bevor der volle ~5,3-GB-`DDn`-Lauf nötig wird. Details zur Herkunft, der Fehler-Tabelle und dem
Reproduktionsweg stehen in der begleitenden `TestFehler/README.md` neben der GML-Datei. **Die Tabelle
ist bewusst nicht laufend aktualisiert** — viele der ursprünglich extrahierten Fälle heilen inzwischen
bereits erfolgreich, siehe `doc/DevelopmentLog.md`. Jede dort behobene Ursache muss am Ende trotzdem
gegen den vollen `DDn`-Lauf validiert werden, da die Beispiele nicht alle realen Vorkommen abdecken.

## Nicht verhandelbare Geometrie-Invarianten (Pipeline)

1. `BuildingPart.Points` bleibt die unveränderte Originalkoordinatenquelle. Originalpunkte werden nicht gemittelt, projiziert, gerundet oder durch einen Repräsentanten ersetzt.
2. Die einzige allgemeine geometrische Deduplizierung läuft global in 3D zu Beginn. Ihr Ergebnis sind ausschließlich virtuelle Vertex-IDs und Mitgliedschaften; der kleinste Index ist keine geometrische Repräsentantenkoordinate.
3. In `SolidMesh` gespeicherte Suchpunkte dürfen Mittelwerte zur robusten Suche verwenden. Sie sind keine Ausgabe- oder Originalkoordinaten.
4. Alle Healer-Schritte arbeiten über globale virtuelle Vertex-Indizes; Beziehung zu Originalpunkten bleibt über `VertexMap`, `OriginalPointOfVertex`, `PlaneFitGroup` und Bitsets erhalten.
5. Punkte werden relativ zum unveränderten `BuildingPart.Anchor` gespeichert. Der Anchor ist die Bounding-Box-Mitte der tatsächlich behaltenen Importpunkte und wird auf das Dezimalraster gerundet.
6. Lokale Ebenensysteme verwenden die Projektion des BuildingPart-Ursprungs, also des auf den Anchor reduzierten Punkts `(0,0,0)`, als stabilen Bezug.
7. Eine physische Kante ist im Dreiecksnetz über den gegenüberliegenden Vertex adressiert. Der Twin ist der gespiegelte Halfedge. Änderungen an Navigation oder Triangulation müssen diese Konvention einhalten.
8. Der Ghost-Vertex steht in jedem Ghost-Dreieck ausschließlich an Ecke 2. Ghost-Fächer modellieren Außenbereiche und Polygonlöcher, ohne diese topologisch zu vermischen.
9. Mutationen, die mehrere Surfaces oder das Solid betreffen, müssen vor dem Commit vollständig validiert werden. Ein fehlgeschlagener Zwischenschritt darf kein teilweise verändertes Modell hinterlassen.
10. Unterschiedliche Solid-Komponenten eines BuildingParts dürfen beim Stitching, Boundary-Alignment, HoleClosing oder Merge nicht versehentlich verbunden werden. Das gilt seit der Building-weiten Heilung genauso für unterschiedliche BuildingParts desselben Buildings, die kein gemeinsames Solid bilden sollen (siehe Architekturabschnitt zu `CityGmlHealer`).

## Standardprüfung vor einem Commit

```powershell
dotnet build CityGmlHealer.slnx -c Debug -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Debug -p:Platform=x64
dotnet build CityGmlHealer.slnx -c Release -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Release -p:Platform=x64
.\tools\Test-CityGmlHealer.ps1 `
  -TestDataPath 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein'
git diff --check
```

`DDn` ist der Performancebenchmark, `TestKlein` der verpflichtende Korrektheitsbenchmark. Änderungen werden zuerst mit TestKlein fachlich abgesichert und erst danach mit DDn hinsichtlich Laufzeit, Allokationen und Fehlerprofil bewertet.

## Aktueller Stand & offene Punkte

**TestKlein (Korrektheitsbenchmark), letzter bekannter Stand:** 9/14 Buildings, 9/19 BuildingParts,
9 Ausgabe-Solids geheilt; die 5 verbleibenden Fehler sind allesamt verifizierte echte Datenfehler (1x
`orientation-conflict`, 4x `solid-components-overlap`, siehe `doc/DevelopmentLog.md`). 35/35
MSTest-Regressionsprüfungen erfolgreich (Debug und Release, x64).

**DDn (Performance-/Datenqualitätsbenchmark), letzter bekannter Stand (Release-Build, VOR
`CoplanarUnion`, mit `--functions`-Filter):** 5.058 von 82.937 Buildings fehlgeschlagen (6,10 %);
davon entfallen nur 513 (0,62 %) auf Pipeline-Phasen VOR den Solid-Validierungs-Invarianten -- der
Rest sind von `SolidValidation` korrekt zurückgewiesene, echte Geometriedefekte in den Rohdaten, kein
Pipeline-Bug (per Stichproben verifiziert, siehe `doc/DevelopmentLog.md`). Größte Fehlerkategorie:
`solid-components-overlap` (4.484 Buildings), danach `orientation-conflict` (219). Die automatische
Overlap-Musterklassifikation verteilt die 4.484 Fälle auf 3.494× `partial-overlap`, **978×
`embedded-appendage`** (Schornstein-Muster, perspektivisch per Solid-Vereinigung heilbar) und 12×
`contained-overlap`; alle 61 `solid-not-watertight`-Fälle klassifizieren sich als
`GE_S_NON_MANIFOLD_EDGE` (Kante mit >2 Flächen), kein einziger als echte offene Kante.
`SurfaceMerge|unexpected-exception` (`System.OverflowException`, siehe `doc/DevelopmentLog.md`) ist
auf 0 behoben.

**DDn OHNE `--functions`-Filter (alle Gebäude, 141.622 statt 82.937 -- seither erstmals so
gemessen, direkt vergleichbar nur mit sich selbst):** Baseline (vor `CoplanarUnion`) 6.782
fehlgeschlagene Buildings (4,79 %); mit `CoplanarUnion` 6.788 (4,79 %, **netto +6**, siehe
„CoplanarUnion"-Abschnitt oben für die volle Herleitung). Release-Performance (Laufzeit/Allokationen)
gegen `doc/PerformanceBaseline.md` wurde seit der Building-weiten Heilung noch nicht formell neu
gemessen.

**Wichtigster offener Punkt (Algorithmus-Lücke, keine Datenqualität):** Zwei BuildingParts desselben
Buildings sollen nur dann vom Stitching zu einem gemeinsamen Solid zusammengefasst werden, wenn dies
fachlich korrekt ist (siehe Architekturabschnitt zu `CityGmlHealer`) — im Regelfall soll **jedes
BuildingPart zu seinem eigenen Solid heilen**, auch wenn es ein Nachbarteil berührt. Das ist aktuell
noch nicht in jedem Fall zuverlässig so. Eine spätere, bewusste Vereinigung mehrerer korrekt
geheilter Solids zu einem gemeinsamen Solid ist eine eigenständige Zukunftserweiterung, kein Ersatz
für diese Korrektur. **Änderungen an der Stitching-/Pairing-Logik in diese Richtung nur nach
expliziter Rücksprache.**

Weitere offene Punkte (Details und Herleitung in `doc/DevelopmentLog.md`):

- `orientation-conflict`: echter Wicklungsfehler in den Rohdaten (ungerader Zyklus im
  Paritäts-Constraint-Graphen), mathematisch nicht ohne Raten automatisch auflösbar. Diagnose wurde
  verbessert (betroffene `GmlId`s werden gemeldet), eine automatische Auflösung ist bewusst nicht
  vorgesehen.
- `rounded-triangle-collapsed`: ein Fixversuch wurde verworfen, da er 5 vorher valide Gebäude neu zum
  Scheitern brachte (falscher Prüfungsort). Bleibt ein offener, bislang nicht durch Ebenenlockerung
  behebbarer Grenzfall.
- `boundary-edge-not-splittable` (Restfall `DESNALK0q5003JVI`): kollineare Splitpunkte werden nicht
  auf die Nachbarkante umgeleitet.
- Ein Teil von `hole-closing-failed`, `open-boundaries-remain` und `CollinearCleanup|
  collinear-cleanup-residual-boundary` teilte einen gemeinsamen Root Cause: eine entartete
  2-Vertex-Randschleife ("Digon") oder eine echte Flächenüberdeckung zwischen zwei koplanaren
  Flächen DERSELBEN Solid-Komponente, die `Stitching.CanPair` korrekt als deckungsgleich/nicht
  paarbar ablehnt. Dafür zuständig ist jetzt `CoplanarUnion` (siehe eigener Abschnitt unten) --
  Nachfolger des inzwischen entfernten `DuplicateSurfaceElimination` (deckte nur den engen
  Teilmengen-/Identitätsfall ab, siehe `doc/DevelopmentLog.md` Einträge 37-39 für dessen Historie).
- `Analyzer.csproj` fehlte in `CityGmlHealer.slnx` die `Release|x64`-Plattformzuordnung (nur
  `Debug|x64` war gemappt, alle anderen Projekte nutzen korrekt den Wildcard `*|x64`) -- **behoben
  (18. Juli 2026).** Dadurch baute ein Solution-weiter Release-Build das Analyzer-Projekt
  stillschweigend als `AnyCPU` statt `x64` (eigenes, separates Ausgabeverzeichnis
  `Analyzer/bin/Release/net10.0-windows/`), während `dotnet run --project Analyzer` ohne explizites
  `-p:Platform=x64` ebenfalls auf das (davon unabhängige) `AnyCPU`-Standardverzeichnis auswich. Ein
  dadurch entstandener, vermeintlicher Debug/Release-Nichtdeterminismus-Fund (`DESNALK0q8006S7u`,
  vorheriger Stand dieses Dokuments) war ein Artefakt dieses Mappings (Vergleich von veraltetem
  Debug/AnyCPU- gegen aktuellen Release/AnyCPU-Code, nicht zweier echter Konfigurationen) und ist
  damit ebenfalls hinfällig -- nach dem Mapping-Fix sind Debug- und Release-Ergebnisse für dasselbe
  Gebäude bytegenau identisch. **Lehre:** Analyzer-Aufrufe für Debug/Release-Vergleiche weiterhin mit
  explizitem `-p:Platform=x64` versehen (Vorsichtsmaßnahme gegen künftige ähnliche
  Solution-Mapping-Lücken), zusätzlich zur jetzt korrekten `.slnx`.
- `Analyzer/Program.cs` hatte zwei weitere, unabhängig davon veraltete Fest-Defaults -- **behoben (18.
  Juli 2026, im Zuge der `CoplanarUnion`-Root-Cause-Analyse gefunden):** `Precision(3, 0.05, 0.02)`
  wich von `citygml2sqlite`s tatsächlichem Default (`3, 0.001, 0.001`) ab, und der hartcodierte
  Funktionsfilter `["1000", "1100", "9998"]` wich von dessen Default (leer = kein Filter) ab. Beide
  Abweichungen ließen den Analyzer denselben Fall potenziell ANDERS heilen als der reale
  Produktionslauf, bzw. ein Ziel-Building mit anderem Funktionscode gar nicht erst finden. Jetzt
  decken sich beide Defaults bewusst mit `citygml2sqlite`s `ParseArguments`.
- Steiner-Punkt-Kollision beim Constrainen in `SolidMesh.TryInsertSteinerPointOnEdge` (genutzt von
  `SurfaceMerge`): strukturell schwieriger zu beheben als die analoge `CoordinateRepair`-Kollision,
  aber durch ein bestehendes Sicherheitsnetz vor stiller Korruption geschützt.
- Gezielte Tests für tatsächlich ausgeführtes planares HoleClosing und den Ear-Clipping-Fallback
  fehlen noch (beide Zähler waren in TestKlein bisher immer null).
- Surface-Attribute bei Merge/Split/Export werden nur über eine deterministische Survivor-Regel
  behandelt, nicht fachlich geometrieabhängig.
- `TestFehler/README.md`s Fehlertabelle ist veraltet; ein vollständiger Refresh steht noch aus.
- Release-Performance-Messung (Laufzeit/Allokationen) gegen `doc/PerformanceBaseline.md` seit der
  Building-weiten Heilung steht noch aus.
- `solid-components-overlap` ist mit 4.484 von 5.061 DDn-Fehlern (89 %) die mit Abstand größte
  Einzelursache. Root-Cause-Fixes dafür (echte Datenfehler in den Rohdaten, siehe
  `doc/DevelopmentLog.md`) sind bewusst noch nicht angegangen. Die früher manuell identifizierten
  Muster werden **standardmäßig automatisch klassifiziert** (`pattern`-Parameter am `GE_SO_BUILDINGPARTS_OVERLAP`-Issue, siehe „Fehler- und
  Qualitätsmodell"): `embedded-appendage` = Schornstein-/Turmaufsatz fälschlich vom Erdgeschoss statt
  ab Dachhöhe modelliert (TestKlein: `DESNALK0pF001gmt`; DDn: 978 Buildings), `contained-overlap` =
  Grundriss enthalten bei abweichender Sockelhöhe (`DESNALK0pF001iaq`), `partial-overlap` =
  doppelt/inkonsistent erfasste Gebäudemasse (`DESNALK0pF001iMM`, `DESNALK0pF001hmm`; DDn: 3.493).
  **Perspektive -- Strategiediskussion begonnen, dann bewusst pausiert (18. Juli 2026):**
  `embedded-appendage` wäre potenziell durch eine spätere Solid-Vereinigung lösbar (siehe
  „Wichtigster offener Punkt" oben) -- ein Schornstein/Turmaufsatz UND sein Trägergebäude würden dann
  bewusst zu einem gemeinsamen Solid verschmolzen statt als Überlappung abgelehnt; die automatische
  Klassifikation liefert dafür bereits die Kandidatenliste frei Haus. Eine erste Strategieskizze
  (siehe `doc/DevelopmentLog.md` für den vollständigen Stand) verwarf ein allgemeines 3D-CSG als zu
  aufwändig/riskant zugunsten eines eng zugeschnittenen Verfahrens (vertikaler Schnitt des Anbaus
  gegen die Trägerdachfläche(n), Loch-Differenz statt Union, Wiederverwendung der
  Winding-CDT-/Boundary-Alignment-Technik). **Der Nutzer hat diese Arbeit ausdrücklich pausiert** --
  möglicherweise existiert bereits eine passende Lösung in einem anderen, noch aufzuräumenden Projekt.
  Kein Code für dieses Feature wurde geschrieben; nur die Strategieskizze ist dokumentiert. Vor einer
  Wiederaufnahme: mit dem Nutzer klären, ob die externe Lösung übertragen werden soll oder die hier
  skizzierte Eigenimplementierung weiterverfolgt wird.
- Quality ADE-Integration: alle drei geplanten Stufen (A Fehlerklassifikation, B
  Heilungsdokumentation, C Lauf-Metadaten) sind umgesetzt, siehe „Fehler- und Qualitätsmodell".
  Restpunkte darüber hinaus: die Fehlercode-Abdeckung umfasst die aktuell tatsächlich erkennbare
  Teilmenge der ADE-/val3dity-Taxonomie (weitere Codes bei Bedarf), und eine ADE-konforme
  CityGML-XML-AUSGABE (statt SQLite) ist nicht Teil des Projekts.

## Relevante Einstiegspunkte

- CLI und Produktionspfad: `citygml2sqlite/Program.cs`
- Pipeline: `CityGmlHealer/Healer.cs`
- Deduplizierung und Plane-Vorbereitung: `CityGmlHealer/Healing/InitialGeometry.cs`
- Winding-CDT: `CityGmlHealer/Healing/SurfaceIngest.cs`
- Solid-Komponenten und Orientierung: `CityGmlHealer/Healing/Stitching.cs`
- Boundary-Alignment und Lochschluss: `CityGmlHealer/Healing/HoleClosing.cs`
- Paarweise Überlappungs-Vereinigung: `CityGmlHealer/Healing/CoplanarUnion.cs`
- Winding-Merge: `CityGmlHealer/Healing/SurfaceMerge.cs`
- Solidweite Vereinfachung: `CityGmlHealer/Healing/CollinearCleanup.cs`
- Endkoordinaten: `CityGmlHealer/Healing/CoordinateRepair.cs`
- DTO-Export: `CityGmlHealer/Export/SurfaceExport.cs`
- Solid-Validierung (Invarianten 1/2/3/5): `CityGmlHealer/Export/SolidValidation.cs`
- Gemeinsames Netz: `CityGmlHealer/Mesh/SolidMesh*.cs`
- Benchmark: `tools/Test-CityGmlHealer.ps1`
- Messhistorie (Performance): `doc/PerformanceBaseline.md`
- Detaillierte Fix-/Analyse-Historie: `doc/DevelopmentLog.md`

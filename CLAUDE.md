# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Projektüberblick

CityGmlHealer liest CityGML-Dateien (LOD2-Gebäudemodelle, getestete Versionen 1.0, 2.0 und 3.0), „heilt" fehlerhafte BuildingPart-Geometrien (Lücken, doppelte Punkte, degenerierte Polygone, nicht-planare Flächen) zu **validen, geschlossenen Solids** und schreibt die Ergebnisse in eine SQLite-Datenbank (`BuildingParts.db` im Eingabeordner).

## Befehle

```powershell
# Build (Solution im neuen .slnx-Format, Plattform ist immer x64)
dotnet build CityGmlHealer.slnx

# Ausführen (CLI-Einstiegspunkt)
dotnet run --project citygml2sqlite -- "C:\gml-data" --decimals=3 --point-threshold=0.1 --plane-threshold=0.01 --functions=1000,1100
```

- Argumente: Ordner mit `*.gml`-Dateien (Pflicht), `--decimals`, `--point-threshold`, `--plane-threshold`, `--functions` (optional; kommagetrennte CityGML-Gebäudefunktions-Codes, z. B. `1000,1100`; wird `--functions` weggelassen, werden alle enthaltenen Gebäude eingelesen und repariert), `--verify` (SQLite-Integrität nach dem Lauf prüfen), `--metrics[=<pfad>]` (Timing-/Allokations-/Workload-Metriken schreiben).
- `--obj` (Default **aus**): schreibt Source-/Healed-Wavefront-OBJ-Analysedateien neben die GML-Eingabe. Ohne dieses Flag entfällt diese Ausgabe auch im Release-Batch (`DDn`) komplett — spürbar schneller bei großen Läufen. `tools/Test-CityGmlHealer.ps1` setzt `--obj` immer, weil es die OBJ-Anzahl gegen die BuildingPart-Anzahl prüft.
- Das Testprojekt `CityGmlHealer.Tests` enthält 24 MSTest-Regressionsprüfungen (Debug und Release, x64).
- Zielframework ist **net10.0** (CityGmlGeometry) bzw. **net10.0-windows** (übrige Projekte, wegen `SQLitePCLRaw.bundle_winsqlite3`). Nur x64.
- Reale Startargumente für das Debugging stehen in `citygml2sqlite/Properties/launchSettings.json` (verweist auf lokale Testdaten unter `E:\Arbeit\...`).

## Architektur

Vier Projekte mit klarer Schichtung (Abhängigkeiten von unten nach oben):

1. **CityGmlGeometry** — geometrische Grundbausteine, keine Abhängigkeiten.
   - `Precision`: zentrales Toleranz-/Rundungsobjekt (decimals, point-/plane-threshold), wird durch die gesamte Pipeline gereicht.
   - `Planes/`: einheitlicher `Plane`-Werttyp, `PlaneFit` und `PlaneKind` für horizontale, vertikale und allgemeine Ebenen.
   - `BitSet`, `VectorExtensions` (u. a. `TryGetRoundedIntersection` für die direkte Integer-Gitter-Rundung bei Kantenschnitten, siehe Punkt 3) als Hilfsstrukturen.
   - Nutzt `unsafe` und hat Overflow-Checks (`CheckForOverflowUnderflow`) in Debug **und** Release aktiviert.

2. **CityGmlElements** — CityGML-Domänenmodell und I/O.
   - `Elements/`: `CityGmlFile` → `Building` → `BuildingPart` → `Surface` → `SurfaceGeometry` → `PosList`; `SurfaceType` (Ground/Roof/Wall). Jede `Surface` hält genau **eine** `SurfaceGeometry` (kein Array mehr) mit einem `GeometryType`-Enum (`Polygon` oder `TriangulatedSurface`, offen für spätere Erweiterungen): `Polygon` = klassisches Polygon (Außenring + ggf. Löcher), `TriangulatedSurface` = jede `PosList` ein unabhängiges Dreieck, keine Loch-Hierarchie. `PosList` (bewusst nicht mehr „LinearRing" genannt, da sie auch ein Dreieck sein kann) trägt nur `Quality`; die eigentlichen Punkte liegen wie zuvor in `BuildingPart.Points`. `BuildingPart` referenziert PosList-Punkte über ein zweistufiges CSR-Layout (`SurfacePosListIndices`, `PosListPointIndices`) — die frühere Polygon-Zwischenebene ist entfallen.
   - **Building-weites Koordinatensystem (seit 16. Juli 2026):** `Building` trägt jetzt selbst `Anchor`/`Min`/`Max`/`Points`/`BuildingPartPointOffsets`. `Building.Points` ist das EINE physische Backing-Array aller Punkte aller seiner `BuildingPart`s (in Teile-Reihenfolge konkateniert); `BuildingPartPointOffsets` ist der CSR-Bereichsindex (analog zu `SurfacePosListIndices`), der jedem Teil seinen Abschnitt zuweist. `BuildingPart.Points` ist dadurch kein eigenes Array mehr, sondern `ReadOnlyMemory<Vector256<double>>` — eine kopierfreie Sicht auf genau diesen Abschnitt. Alle Teile eines Buildings teilen so denselben, auf `Precision.Decimals` gerundeten Anchor (`BuildingPart.Anchor == Building.Anchor` für jedes Teil), statt wie zuvor je einen eigenen, unabhängig um die eigene BoundingBox-Mitte zentrierten Anchor zu haben. `ReadCityGml.XmlReader.cs` liest dafür zweistufig: `CreateBuildingPart` liefert zunächst ABSOLUTE (unverschobene) Koordinaten je Teil, `TryReadBuilding` bildet danach die kombinierte BoundingBox über alle Teile, bestimmt den gemeinsamen Anchor und verschiebt/schreibt alle Punkte in einem Rutsch (`ApplyBuildingAnchor`). Diese vier Building-Felder gelten nur für den EINGELESENEN Zustand -- nach dem Healen ersetzt der Aufrufer `BuildingParts` per `with`-Ausdruck, ohne sie nachzuführen (nichts liest sie zu diesem Zeitpunkt). Motivation: Solid-Komponenten verschiedener Input-BuildingParts desselben Gebäudes sind dadurch direkt vergleichbar (Vorarbeit für künftige gebäudeweite Korrekturen); die Healer-Pipeline selbst bleibt unverändert pro-BuildingPart, unabhängig von `Building`.
   - `ReadCityGml`: XML-Parsing (LINQ to XML, versionsneutral über lokale Namen; getestete Building-Namespaces: 1.0, 2.0 und 3.0), filtert Gebäude nach Funktionscodes. Liest genau eine Geometrie je Surface (`gml:Polygon` oder best-effort `gml:TriangulatedSurface`); ein zweites Vorkommen wird nicht gelesen, nur als Issue vermerkt.
   - `Quality/`: versionsneutrales, an die CityGML Quality ADE angelehntes Modell aus `QualityResult`, lokalisierten `QualityIssue`s und getrennten `RepairAction`s. `GeometryTargetKind` kennt `SurfaceGeometry` und `PosList` als eigene Zielebenen (statt der früheren `Polygon`/`LinearRing`-Werte); `GeometryTarget` entsprechend `GeometryIndex`/`PosListIndex`.
   - `WriteSqlite`: SQLite-Persistenz (Microsoft.Data.Sqlite mit winsqlite3). Dreistufiges Schema `Surfaces` → `SurfaceGeometries` (mit `GeometryTypeId`-Lookup, analog zu `SurfaceTypes`) → `PosLists` — spiegelt das DTO-Modell 1:1, keine eigene `Polygons`-Tabelle mehr.

3. **CityGmlHealer** — der eigentliche Heilungsalgorithmus.
   - `Healer.TryHeal(...)`: globale Pipeline aus Dedup/Plane-Fit, Surface-Ingest, Stitching, Lochschluss, Surface-Merge, Kollinearbereinigung, Koordinaturreparatur und Export.
   - `Mesh/SolidMesh*`: ein gemeinsames, indexbasiertes Dreiecksnetz für das gesamte BuildingPart. Alle Flächen verwenden globale Punktindizes; constrained Delaunay-Operationen arbeiten auf flachen `int`-Arrays mit Ghost-Dreiecken und Integer-Raster.
   - `Healing/`: getrennte Pipelinephasen; `Export/SurfaceExport` erzeugt je Solid-Komponente ein Ausgabe-BuildingPart.

4. **citygml2sqlite** — CLI (`Program.cs`): Argument-Parsing, Datei-Schleife, Fortschrittsausgabe, Erfolgs-/Fehlerstatistik.

## Performance-Stil

Der Code ist bewusst auf Performance getrimmt — beim Bearbeiten diesen Stil beibehalten:
- 3D-Punkte sind `Vector256<double>` (x, y, z, w=0), 2D-Punkte `Vector128<double>`; SIMD-Intrinsics statt eigener Vektorklassen. Punkte werden relativ zu einem `Anchor` (Bounding-Box-Mitte) gespeichert.
- Vorab dimensionierte Listen/Arrays, wiederverwendete Cache-Collections als Felder (`_cavityQueue` usw.), `stackalloc`, `ArrayPool`, `Span`/`ReadOnlySpan` in Signaturen.
- Fehlerbehandlung über `bool Try...(..., out ...)`-Muster plus Fehler-Flags, nicht über Exceptions.

## Debug-Ausgaben

- Im DEBUG-Build löscht `Program.Main` beim Start alle `*.obj`/`*.svg` neben der EXE.
- `SolidMesh.WriteObj(...)` und `BuildingPart.WriteObj(...)` schreiben Wavefront-OBJ-Dateien. Im DEBUG-Build sammelt `HealerDiagnostics` Batch-Zähler, die `Program.Main` am Ende ausgibt.

## Solid-Validierungs-Invarianten

Das Ziel jeder Heilung ist ein **geometrisch valides Solid**. Folgende Bedingungen sind nicht verhandelbar und müssen zumindest im DEBUG-Build verifiziert und protokolliert werden:

**Umsetzungsstatus (seit 16. Juli 2026):** Invarianten 1, 2, 3 und 5 werden jetzt tatsächlich geprüft --
`CityGmlHealer/Export/SolidValidation.cs` (komplett `#if DEBUG`, wie `HealerDiagnostics`), eingehängt in
`Healer.Heal` direkt nach erfolgreichem `SurfaceExport`. Ein Verstoß lässt den Heal-Vorgang bewusst hart
scheitern (`HealingPhase.SolidValidation`, Gründe `solid-not-watertight`, `solid-orientation-conflict`,
`solid-surface-not-planar`, `solid-components-overlap`) statt nur zu zählen -- Nutzer-Entscheidung, da nur
so garantiert ist, dass ein als erfolgreich gemeldetes BuildingPart tatsächlich korrekt ist. Prüft immer
das EXPORTIERTE `BuildingPart[]`-Ergebnis, nicht den internen `SolidMesh`-Zustand, damit auch Export-eigene
Fehler (Ring-Sammlung, Loch-Zuordnung, Dreiecks-Export) erfasst werden. Invariante 4 war bereits zuvor
durch `SurfaceExport` selbst erzwungen.

1. **Water-tight (geschlossene Hülle):** Jede innere Kante des exportierten Solids muss exakt zwei anliegende Flächen besitzen. Offene Randkanten zeigen ein Loch an und machen das Solid ungültig. Implementiert zusammen mit Invariante 2 in EINEM gerichteten Kantendurchlauf über alle Polygon-Ringe und TriangulatedSurface-Dreiecke: jede ungeordnete Kante muss genau zwei gerichtete Vorkommen haben.
2. **Konsistente Orientierung:** Alle Flächennormalen müssen konsistent nach außen zeigen (outward-facing). Verstöße zeigen sich im selben Kantendurchlauf, wenn beide Vorkommen einer Kante in dieselbe statt in entgegengesetzte Richtungen zeigen.
3. **Planarität der Polygon-Surfaces:** Jede Surface mit `SurfaceGeometry.GeometryType == GeometryType.Polygon` muss eben sein. Der maximal zulässige Abstand eines Punktes von der Regressionsebene beträgt `maxRoundingOffset = sqrt(3) / 2 * Precision.DecimalsThreshold`. Surfaces mit `GeometryType.TriangulatedSurface` dürfen je `PosList` (= Dreieck) eine eigene Ebene haben — diese wird bei Bedarf aus den drei Eckpunkten berechnet. Die Regressionsebene wird über `PlaneFit.TryHorizontal/TryVertical/TryGeneral` bestimmt (dieselbe Eigenwert-/Kleinste-Quadrate-Methode wie beim internen Fitten) -- ein zunächst verwendeter Newell-Normalen-Schätzer war für die enge Toleranz empirisch zu ungenau (siehe Punkt 18 unten).
4. **Zusammenhängende Surface-Komponenten (Export-Pflicht):** Eine Surface im Ausgabe-BuildingPart darf beim Export **nur aus einer einzigen zusammenhängenden Komponente** bestehen — entweder einem `SurfaceGeometry` mit `GeometryType.Polygon` (ein Außenring + ggf. Löcher) oder einem `SurfaceGeometry` mit `GeometryType.TriangulatedSurface` (alle realen CDT-Dreiecke EINES `SurfaceBlock`s als PosList-Liste, nicht als einzelne Polygone). Sind nach der Heilung mehrere nicht zusammenhängende Komponenten einer semantischen Surface vorhanden (mehrere `SurfaceBlock`s mit demselben `SourceSurfaceIndex`, oder mehrere unabhängige Außenringe innerhalb eines Blocks), **erzeugt `SurfaceExport` eine neue eigenständige Surface je Komponente**. Surface-/Geometrie-ID und Attribute der Ursprungs-Surface werden auf die erste Komponente übertragen; weitere Surfaces erhalten eine `__component_n`-Ableitung beider IDs, denselben Typ und **keine** Attribute.
5. **Keine räumliche Überlappung zwischen Solid-Komponenten:** Zerfällt ein eingelesenes BuildingPart in mehrere getrennte Solid-Komponenten, **dürfen sich diese räumlich nicht überlappen**. Diese Bedingung ist im DEBUG-Build nach dem `SurfaceExport` zu prüfen und ein Verstoß in `HealerDiagnostics` zu protokollieren. Zwei Solids dürfen sich Randflächen (gemeinsame Grenzflächen) teilen, aber kein Volumen des einen darf im Inneren des anderen liegen. Heuristischer Test (kein exakter CSG-Beweis): Flächenschwerpunkte je Solid (Polygon-Außenringe per Ohrabschneiden trianguliert, Löcher ignoriert) werden per Ray-Casting-Parität gegen alle Dreiecke des jeweils anderen Solids geprüft -- ein Schwerpunkt gilt nur dann als ECHT innerhalb, wenn ALLE von fünf fest verdrahteten, unterschiedlichen Strahlrichtungen übereinstimmend eine ungerade Kreuzungszahl liefern (ein einzelner Ray-Cast ist an Kanten/Ecken des Zieldreiecksnetzes numerisch instabil, besonders bei echten Berührungen zweier Solids -- siehe Punkt 18).

## Aktueller Ergebnisstand (Stand: 16. Juli 2026)

- 14 Buildings, 19 Eingabe-BuildingParts, 19 erfolgreich geheilte BuildingParts, 0 fehlgeschlagene BuildingParts.
- 26 valide Ausgabe-Solids, SQLite-Verifikation erfolgreich (508 Surfaces, davon 55 trianguliert; 748 PosLists).
- 24 von 24 MSTest-Regressionsprüfungen erfolgreich (Debug und Release, x64).
- Reproduzierbarer Lauf: `.\tools\Test-CityGmlHealer.ps1 -TestDataPath 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein'`
- Parameter des verifizierten Release-Laufs: `decimals=3`, `point-threshold=0.05`, `plane-threshold=0.02`, Funktionen `1000,1100,9998`.
- Seit 15. Juli 2026 zusätzlich umgesetzt: Solid-Validierungs-Invariante 4 wird jetzt tatsächlich erzwungen (`SurfaceExport` erzeugt je nicht zusammenhängender Komponente eine eigene Surface statt einer Multi-Polygon-Surface). `SurfaceGeometry` ersetzt das alte `Polygon[]`-Modell (eine Geometrie je Surface); das frühere `IsTriangulated`-Bool wurde noch am selben Tag durch das erweiterbare `GeometryType`-Enum ersetzt und `LinearRing` in `PosList` umbenannt (kein Ring mehr, sondern auch Dreieck). SQL-Schema entsprechend dreistufig `Surfaces` → `SurfaceGeometries` (mit `GeometryTypeId`-Lookup) → `PosLists`, keine eigene `Polygons`-Tabelle mehr. OBJ-Analyseausgabe ist per `--obj` jetzt optional (Default aus). `doc/DevelopmentHandoff.md` wurde entfernt, da vollständig in dieser Datei aufgegangen.
- **Voller `DDn`-Lauf validiert (16. Juli 2026, nach den `TestFehler`-Fixes 1/8/10/11/13/14/15 und Thema B/`CoordinateRepair`):** 95.167 von 95.337 BuildingParts geheilt, **Fehlerquote 0,18 %** (170 Fehler, vorher 2,22 % / 2.113 Fehler am 16. Juli vor diesen Fixes). `CollinearCleanup|collinear-cleanup-failed` 1.692 → 5, `HoleClosing|hole-closing-failed` 174 → 0, `StitchingAndBoundaryAlignment|fixed-ring-invalid` 51 → 0 -- alle drei praktisch verschwunden. `ambiguous-edge-owners` (118, vorher 114) und `orientation-conflict` (4) bewusst unveraendert (Datenqualität/echte Grenzfälle, kein Pipeline-Bug). Neu bei diesem Datenvolumen sichtbar: `boundary-edge-not-splittable` 12, `rounded-triangle-collapsed` 27 (Thema B deckte nur 2 von vielen Instanzen ab -- weitere Root Causes für Dreieckskollaps liegen vermutlich anderswo, noch nicht analysiert), `Restitching|open-boundaries-remain` 1 (der in "Empirisch nicht beobachtete Fehlerfälle" dokumentierte Fall ist jetzt erstmals aufgetreten -- die dortige Einschätzung sollte bei Gelegenheit revidiert werden). 82.937 Buildings, 96.079 BuildingParts, 95.978 Ausgabe-Solids, SQLite-Verifikation `OK`. Laufzeit 56,65 s (99 GML-Dateien, 4,3 GB, ohne `--obj`).
- **`SolidValidation` erstmals gegen den vollen `DDn`-Lauf verifiziert (16. Juli 2026, DEBUG-Build, da die Prüfung `#if DEBUG` ist):** 93.090 von 95.337 BuildingParts geheilt, Fehlerquote **2,36 %** (2.247 Fehler). Die acht vorher bekannten Fehlerursachen (`collinear-cleanup-failed` 5, `open-boundaries-remain` 1, `ambiguous-edge-owners` 118, `boundary-edge-not-splittable` 12, `orientation-conflict` 4, `unsafe-inserted-vertex-alias` 1, `rounded-triangle-collapsed` 27, `segment-constraint-failed` 2 -- Summe 170) sind **exakt unverändert** gegenüber dem Lauf ohne `SolidValidation`, bestätigt, dass der Building-weite Anchor-Umbau (Teil 1) keine Regression verursacht hat. Die komplette Differenz (2.247 − 170 = 2.077) sind NEUE, bisher unentdeckte `SolidValidation`-Funde: `solid-surface-not-planar` 1.251, `solid-orientation-conflict` 778, `solid-components-overlap` 31, `solid-not-watertight` 17. Zwei Fälle aus `TestKlein` (`DESNALK0pF001g4s` echter Orientierungswiderspruch zwischen zwei Dreiecken derselben triangulierten Wandfläche; `DESNALK0q80044Y6` echte Volumenüberlappung zweier Solid-Komponenten, per fünf unabhängigen Strahlrichtungen einstimmig bestätigt) wurden händisch mit dem Analyzer verifiziert und sind **keine Validator-Fehlalarme**, sondern reale, bisher durch keine Prüfung erkannte Exportdefekte -- Root-Cause-Analyse und Behebung sind bewusst NICHT Teil dieser Sitzung (Umfang war die Invarianten-Prüfung selbst), siehe „Bewusst offene Folgearbeiten". `Test-CityGmlHealer.ps1`-Defaults auf die neue TestKlein-Baseline (17/19 geheilt, 21 Solids, `solid-orientation-conflict=1;solid-components-overlap=1`) aktualisiert.
- **`solid-orientation-conflict` (778 Fälle) -- Root-Cause gefunden und BEHOBEN (16. Juli 2026, Nutzer-Rückfrage "warum werden beim Export überhaupt Dreiecke verändert?"):** `SurfaceExport.TryAddTriangulatedSurface` korrigierte bislang die Windung JEDES Dreiecks EINES gelockerten Blocks unabhängig gegen die EINE gemittelte `block.Plane.Normal` (`signedDoubleArea = Dot(cross, block.Plane.Normal); if (signedDoubleArea < 0) (b, c) = (c, b);`). Git-Historie zeigt: ursprünglich (vor Commit `720a3a3`, "Restore winding-based surface healing") war das ein reiner PRÜF-Mechanismus (Fehlschlag bei Vorzeichenkonflikt), erst `720a3a3` machte daraus eine stille Korrektur. An `DESNALK0pF001g4s` (Block 6, Wand mit kleiner Giebelspitze am oberen Rand) nachgerechnet: die beiden betroffenen Dreiecke (400, 405) waren im Mesh selbst (verifiziert über `TriOpp`-Adjazenz) bereits korrekt UND gegenläufig zueinander gewickelt -- Stitching/`FlipBlockWinding` hatten die Windung längst für den GANZEN Block konsistent nach außen orientiert, bevor der Export überhaupt läuft. Das Problem: die Giebelspitzen-Dreiecke stehen (geometrisch folgerichtig) fast senkrecht zur gemittelten Wandebene (`cross≈(-16.4, 1.6..1.9, ~0)` gegen `planeNormal≈(0.108, 0.994, 0)`, Dot-Produkt dadurch winzig: -0,197 bzw. +0,072) -- bei einem ~90°-Winkel zwischen lokaler Dreiecksnormale und gemittelter Blockebene ist das Vorzeichen numerisches Rauschen und kippte bei genau einem der beiden Nachbardreiecke, wodurch aus einem bereits korrekt gewickelten Paar ein Widerspruch wurde. Der Polygon-Exportpfad (`TryCollectExportRing`) war NICHT betroffen -- er übernimmt die Ringreihenfolge direkt aus der Mesh-Randkette (`Stitching.TryCollectFixedRing` über `mesh.NextBoundaryHalfEdge`), ohne jede Neuausrichtung; `block.Plane.Normal` dient dort nur der 2D-Projektion und der (vorzeichenlosen) Flächen-Kollaps-Prüfung. Fix: die Neuausrichtung in `TryAddTriangulatedSurface` ersatzlos entfernt, nur die orientierungsunabhängige Kollaps-Prüfung (`doubleAreaSquared`) bleibt -- dem Mesh wird vertraut statt es pro Dreieck nachzukorrigieren. Verifiziert: `DESNALK0pF001g4s` heilt vollständig, TestKlein jetzt 18/19 (nur noch `solid-components-overlap` an `DESNALK0q80044Y6` offen, echter Defekt, siehe oben), 24/24 Tests in Debug und Release. Voller `DDn`-Lauf (DEBUG-Build): Gesamtfehler 2.247 → **1.505**, `solid-orientation-conflict` vollständig **778 → 0**, alle anderen Ursachen unverändert oder minimal verschoben (`solid-surface-not-planar` 1.251 → 1.285, `solid-components-overlap` 31 → 33 -- beide Anstiege dadurch erklärt, dass Parts, die vorher schon an der VORGESCHALTETEN Orientierungsprüfung scheiterten, jetzt zum ersten Mal die NACHGESCHALTETEN Planaritäts-/Überlappungsprüfungen erreichen und dort teils neue, ebenfalls echte Funde zutage fördern). `Test-CityGmlHealer.ps1`-Defaults erneut aktualisiert (18/19 geheilt, 22 Solids, nur noch `solid-components-overlap=1`).
- **`solid-surface-not-planar` (1.285 Fälle) -- teilweise geklärt: zwei Validator-Bugs behoben (36 % Reduktion), Rest noch offen (17. Juli 2026)**: Stichproben mit dem Analyzer (`TRACE_VALIDATION`-Instrumentierung, temporär) zeigten zwei getrennte Muster. **(a) Dreieckige Außenringe (Polygon, 3 Punkte, keine Löcher)**: `SolidValidation.TryValidatePlanarity` nutzte bislang je nach `SurfaceType` `PlaneFit.TryHorizontal`/`TryVertical`/`TryGeneral` (dieselbe Dispatch-Logik wie `InitialGeometry.TryFitPlane` beim Heilen). Für eine leicht schräge, aber trivial ebene Wand/Bodenplatte erzwingt `TryVertical`/`TryHorizontal` eine EXAKT vertikale/horizontale Ersatzebene, die nicht durch alle drei Punkte geht -- an `DESNALK0q5003JVv`/`DESNALK0q5003LAT` bis zu 9,0e-3 statt 8,7e-4 Toleranz, obwohl JEDE Ebene durch drei nicht kollineare Punkte diese trivial exakt enthält (dieselbe Ausnahme wie bereits für `GeometryType.TriangulatedSurface`-Dreiecke). Fix: dreieckige Außenringe ohne Löcher werden jetzt wie TriangulatedSurface-Dreiecke von der Planaritätsprüfung ausgenommen. **(b) Größere Ringe:** unabhängig davon wird jetzt IMMER `PlaneFit.TryGeneral` verwendet statt der SurfaceType-Dispatch -- die achsenausgerichteten Spezialfälle sind eine bewusste HEILUNGS-Heuristik (LOD2-Gebäude zu kanonischen Formen zwingen), für die reine Nachprüfung "liegt das Ergebnis auf irgendeiner Ebene" ist die Achsenannahme nicht Teil von Invariante 3 und erzeugt denselben künstlichen Fehler. Verifiziert: beide betroffenen Dreieck-Beispiele heilen jetzt vollständig, TestKlein unverändert 18/19/22 (kein TestKlein-Fall betraf diesen Bug), 24/24 Tests in Debug und Release. Voller `DDn`-Lauf: `solid-surface-not-planar` **1.285 → 817** (−36 %), Gesamtfehler 1.505 → 1.041. **Verbleibende 817 Fälle -- Root-Cause gefunden, BEHOBEN, vollständig auf 0 (17. Juli 2026)**: rechnerisch nachgewiesen (Python/NumPy an den 11 realen Punkten von `DESNALK0q5003LKt`): die Toleranz ist ein MAXIMALABSTAND (L∞), aber `PlaneFit.TryGeneral` minimiert die Fehlerquadrat-SUMME (L2, Kleinste Quadrate) -- mathematisch unterschiedliche Kriterien. Die Kleinste-Quadrate-Ebene verletzte die Toleranz an einem Punkt mit 9,68e-4; eine ANDERE Ebene (Minimax, minimiert den maximalen statt den quadratischen Fehler) brachte alle 11 Punkte auf nur 6,80e-4 -- die Fläche WAR die ganze Zeit eben, die Kleinste-Quadrate-Ebene war nur nicht die beste verfügbare Referenz für eine Maximalabstandsprüfung. Fix: `SolidValidation.RefineToMinimaxPlane` nimmt die Kleinste-Quadrate-Ebene nur noch als Startwert und verfeinert sie per Pattern-Search (Kompassmuster auf der Einheitssphäre, 2 Freiheitsgrade -- der optimale Ebenenversatz `D` ist für eine feste Normale trivial der Mittelpunkt zwischen minimaler und maximaler Punktprojektion) zur tatsächlich erreichbaren Minimax-Ebene. Verifiziert: alle vier bekannten Restfälle (`DESNALK0q5003LKt`, `DESNALK0q5003JLo`, `DESNALK0q5003KMz`, `DESNALK0q5003Kiq`) heilen jetzt vollständig, TestKlein unverändert 18/19/22, 24/24 Tests in Debug und Release. Voller `DDn`-Lauf: `solid-surface-not-planar` **817 → 0**, Gesamtfehler 1.041 → **230**. `solid-components-overlap` (33→42) und `solid-not-watertight` (17→18) leicht gestiegen -- wie schon beim Orientierungsfix erwartet: Parts, die vorher an der Planaritätsprüfung scheiterten, erreichen jetzt zum ersten Mal die nachgelagerten Prüfungen und decken dort vereinzelt weitere, ebenfalls echte Funde auf.

## Verbindliche Pipeline (`Healer.Heal`)

Die Reihenfolge ist fachlich gesetzt:

1. `InitialGeometry`: globale 3D-Deduplizierung und Plane-Fit.
2. `SurfaceIngest`: unabhängige CDT jeder Surface mit gerichteter Winding-Klassifikation.
3. `StitchingAndBoundaryAlignment`: Solid-Komponenten, Orientierung und kollineare Randsegmentierungen bestimmen.
4. `HoleClosing`: verbleibende echte Löcher schließen, planar als Surface oder nicht-planar über Ear-Clipping-Dreiecke.
5. `Restitching`: nur nach tatsächlich erzeugten Lochflächen.
6. `SurfaceMerge`: direkt benachbarte kompatible Surfaces prüfen und vollständig neu triangulieren.
7. `CollinearCleanup`: entbehrliche Solidkanten-Vertices entfernen und betroffene Surfaces transaktional neu triangulieren.
8. `CoordinateRepair`: je virtueller Vertex-ID genau eine gerundete Endkoordinate bestimmen.
9. `SurfaceExport`: nach Solid-Komponenten gruppierte BuildingParts erzeugen; dabei Zusammenhang je Surface prüfen und bei Bedarf neue Surfaces anlegen (s. Solid-Validierungs-Invariante 4).

Ein früherer separater `OverlapResolution`-Schritt ist nicht wieder einzuführen. Überlappungen und Orientierungsfehler innerhalb einer Surface sind Aufgabe der initialen Winding-CDT; Überlappungen beim Merge werden ebenfalls durch die Winding-Union behandelt.

## Winding- und Surface-Semantik

- Die CDT-Klassifikation verwendet ausschließlich gerichtete Constraint-Kanten. Von Ghost-Dreiecken mit Winding 0 aus wird über das Netz propagiert; alle realen Dreiecke mit `W != 0` bleiben erhalten.
- Dadurch sind XML-Ringrollen, umgedrehte Ringe, Selbstüberschneidungen und überlagerte Bereiche keine Vorbedingung der Klassifikation. Der Test `SurfaceIngestTests.WindingClassificationUsesDirectedRingsInsteadOfXmlHierarchy` sichert dies ab.
- Mehrere nicht zusammenhängende Winding-Komponenten derselben Eingabe-Surface werden intern in getrennte `SurfaceBlock`s zerlegt. Das ist für ComponentId und Flip-Parität notwendig.
- Intern werden diese Blöcke für Stitching und Merge als eigenständige Einheiten behandelt. Beim Export gilt jedoch Solid-Validierungs-Invariante 4: jede Ausgabe-Surface darf nur eine zusammenhängende Komponente enthalten — nicht zusammenhängende Blöcke führen zu neuen eigenständigen Surfaces.
- Der Reader erzwingt bereits beim Import genau eine Geometrie je Surface (reale Daten enthalten nie mehr als ein Polygon pro Surface; ein zweites `gml:Polygon`/`gml:TriangulatedSurface` wird nicht gelesen, sondern nur als `SurfaceMultipleGeometriesIgnored`-Issue vermerkt). Das interne Mesh-Modell bleibt trotzdem allgemeiner (mehrere `SurfaceBlock`s je `SourceSurfaceIndex`), damit Reparatur und Dreieckszerlegung keine Attribute verlieren.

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
- Mehrdeutige Kanten mit mehr als zwei Eigentümern dürfen nur innerhalb bereits unabhängig bestimmbarer Shell-Komponenten paarweise aufgelöst werden.
- Ground-Surfaces sind die bevorzugten Orientierungswurzeln und dürfen nicht gespiegelt werden.
- Komponenten ohne Ground werden an einem eindeutig aufwärts orientierten Roof verankert. Andere Roof-Surfaces derselben Komponente dürfen durch die Parität dennoch gespiegelt werden.
- Ringnavigation erfolgt über die Real/Ghost-Topologie, nicht über ein globales `Origin -> Halfedge`-Dictionary. Dadurch dürfen mehrere Ringe denselben Vertex berühren.
- **Nutzer-Klarstellung (16. Juli 2026):** Ein Loch in einem Polygon ist im Sinne des Solids ebenfalls ein Rand -- ein Loch-Rand (Interior-Ring), ein Außenrand (Exterior-Ring) derselben Fläche, ein Selbstberührungspunkt EINES Rings (derselbe Ring besucht denselben Vertex zweimal) und die Berührung zweier VERSCHIEDENER Blöcke an einem gemeinsamen Vertex sind konzeptionell derselbe Fall: mehrere Randdurchgänge an einem Vertex, die die Ghost-Fächer-Navigation auseinanderhalten muss. `ReplaceDiscardedTrianglesWithGhostFans`s Verdrahtung (`SetOpp(ghostBases[i]+1, ghostBases[i+1])`, siehe `SolidMesh.cs`) behandelt bislang nur den einfachen, nicht selbstberührenden Fall korrekt: An einem Vertex, den EIN Ring dessselben Blocks zweimal durchläuft (analog zu einem Loch, das den Außenrand an einem Punkt berührt), kann die Ecke-1-Verdrahtung (`_triOpp` an der "Speiche" der Ghost-Dreiecke) einen inzwischen durch mesh-weites Slot-Recycling (siehe `SolidMesh.AllocateTriangle`-Doku) fremdbelegten Dreiecksindex referenzieren, der zur Ingest-Zeit noch dem eigenen Block gehörte. Reproduziert und mit `Twin(...)` direkt nach `SurfaceIngest.TryIngestAll` (VOR jedem Stitching-Aufruf) verifiziert bei `TestFehler`-Gebäude `DESNALK0q5003Jki`, Block 9 (Vertex 14 wird von Block 9s einzigem Außenring zweimal berührt, Grad kollabiert nicht). Noch NICHT behoben -- siehe `plan`/Folgearbeiten für Details zum genauen Reparaturansatz.

## Merge-Bedingungen

- Es werden nur direkt benachbarte Surfaces geprüft; die alte fehleranfällige geometrische Vorfilterung bleibt entfernt.
- Reguläre Merges sind nur zwischen gleichen Surface-Typen erlaubt. Synthetische Lochflächen mit `SurfaceType.None` dürfen in einen semantischen Nachbarn eingehen und selbst entfallen.
- Attribute werden derzeit fachlich ignoriert. Bei zwei Original-Surfaces bleibt deterministisch die frühere `SourceSurfaceIndex`-Surface mit ID und Attributen erhalten.
- Entscheidend sind `PlaneThreshold` und die Outlier-Grenze je unabhängiger `PlaneFitGroup`, nicht nur über die Gesamtmenge aller Merge-Punkte.
- Für eine dreieckige Teil-Surface sind keine Plane-Fit-Outlier zulässig.
- Nach erfolgreichem Merge entfallen Naht und alte innere Triangulation vollständig. Die Union wird aus allen gerichteten Randconstraints per Winding neu trianguliert.
- Vertices dürfen durch den Merge entfallen, die Originalpunktquelle selbst jedoch nicht.

## CoordinateRepair und Export

- Am Ende existiert genau eine Endkoordinate je verwendeter virtueller Vertex-ID.
- Endkoordinaten liegen bereits auf dem durch `Precision.Decimals` festgelegten Raster.
- Höchstens drei aktive Ebenen werden direkt geschnitten. Der Kandidat muss anschließend innerhalb der Rundungstoleranz aller weiterhin verbindlichen Ebenen liegen.
- Nicht gemeinsam erfüllbare Ebenenzwänge werden deterministisch gelockert: billige Dreiecke zuerst, danach synthetische Flächen, Roof, Ground und zuletzt Wall; innerhalb einer Klasse nach Fläche.
- Eine gelockerte nicht-dreieckige Surface wird als **eine** `SurfaceGeometry` mit `GeometryType.TriangulatedSurface` exportiert (eine `PosList` je reales CDT-Dreieck desselben Blocks, kein Polygon je Dreieck mehr — spart erheblich Ausgabegröße). Surface-ID, Typ und Attribute bleiben erhalten.
- Ein solches Dreieck wird anhand seiner echten 3D-Fläche validiert. Die gelockerte alte Surface-Ebene darf nicht erneut als Planaritätsbedingung missbraucht werden; sie dient nur noch als Orientierungshinweis.
- In SQLite darf ein Building nur dann valid sein, wenn alle seine BuildingParts vollständig aus validen Solids bestehen. Bei einem Fehler wird der Pfad bis zur Fehlerquelle invalid geschrieben; valide Nebenpfade des invaliden Buildings dürfen entfallen.

## Importbedingungen

- CityGML-Versionsnummern sind für den Domänenpfad nicht fachlich relevant; der Reader arbeitet soweit möglich über lokale Namen und unterstützt die getesteten Building-Namespaces 1.0, 2.0 und 3.0.
- Bei einer toleranznahen Ringabschlusskoordinate wird nur die letzte Wiederholung entfernt. Die erste Originalkoordinate wird niemals mit ihr gemittelt.
- Die BoundingBox wird danach aus den tatsächlich gespeicherten Punkten neu berechnet, damit die verworfene Schlusskoordinate weder Anchor noch lokale Systeme beeinflusst.

## Fehler- und Qualitätsmodell

- Fehlerpfade verwenden `Try...(..., out ...)` und strukturierte Gründe statt Exceptions als regulären Kontrollfluss.
- Healing-Ergebnisse enthalten Phase, Grund, Geometrieziel und Parameter. Stitching, Boundary-Alignment und SurfaceExport geben bereits granulare interne Fehlerursachen aus.
- Das Quality-Modell in `CityGmlElements/Quality` ist versionsneutral und an die CityGML Quality ADE angelehnt, aber die vollständige Übernahme der ADE-Fehler- und Reparaturtaxonomie ist noch offen.
- Die SQLite-Logs enthalten inzwischen strukturierte Healing-Fehler, nutzen ihr Potenzial für detaillierte geometrische Diagnose aber noch nicht vollständig.

## Empirisch beobachtete Fehlerfälle (Revision einer früheren Einschätzung)

- `Restitching | open-boundaries-remain` (`Healer.cs:176`, ausgelöst wenn nach `HoleClosing` und
  erneutem `Stitching.TryStitchAll` weiterhin offene Randkanten übrig bleiben — der Fall einer nur
  teilweise mit dem Solid verbundenen Fläche): trat in `TestKlein` weiterhin nicht auf (0/19), aber
  im `DDn`-Lauf nach den `TestFehler`-Fixes (16. Juli 2026, 170 von 95.337 Fehlern) erstmals mit
  **1 Vorkommen**. Die vorherige Einschätzung ("empirisch nicht beobachtet, kein Handlungsbedarf")
  ist damit überholt -- bleibt aber weiterhin ein bewusster Hard-Failure des gesamten BuildingParts,
  da mit nur einem einzigen Beleg noch keine fundierte Verwerf-/Toleranz-Logik entworfen werden
  kann. Noch nicht analysiert, welches Gebäude/welche Konstellation dies auslöst -- Kandidat für
  eine künftige Sitzung, sobald sich weitere Vorkommen zeigen oder gezielt danach gesucht wird.

## TestFehler — kuratierter Analyse-Datensatz für offene Fehlerursachen

`E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestFehler\TestFehler.gml` enthält 17 aus `DDn`
extrahierte Gebäude, die dort beim Heilen fehlschlagen — je beobachteter `(Phase, Reason)`-Kombination
mindestens ein Beispiel, für die vier häufigsten zwei (Stand 16. Juli 2026: `CollinearCleanup|
collinear-cleanup-failed` 1.692, `HoleClosing|hole-closing-failed` 174,
`StitchingAndBoundaryAlignment|ambiguous-edge-owners` 114, `StitchingAndBoundaryAlignment|
fixed-ring-invalid` 51 von insgesamt 2.113 realen Fehlern). **Erster Anlaufpunkt für Analyse und
gezielte Tests neuer Heilungslogik**, bevor der volle ~5,3-GB-`DDn`-Lauf nötig wird. Details zur
Herkunft, der vollständigen Fehler-Tabelle und dem Reproduktionsweg stehen in der begleitenden
`TestFehler/README.md` neben der GML-Datei. Jede dort behobene Ursache muss am Ende trotzdem gegen
den vollen `DDn`-Lauf validiert werden, da die 17 Gebäude nicht alle realen Vorkommen abdecken.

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
10. Unterschiedliche Solid-Komponenten eines BuildingParts dürfen beim Stitching, Boundary-Alignment, HoleClosing oder Merge nicht versehentlich verbunden werden.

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

## Bewusst offene Folgearbeiten

1. Fehlerprofil auf `DDn` zweimal gemessen: 16. Juli 2026 vor den `TestFehler`-Fixes 93.224/95.337 geheilt (2,22 %), NACH den Fixes 1/8/10/11/13/14/15 (Selbstberührung, Ghost-Fächer, zwei `KeyNotFoundException`-Abstürze) und Thema B (`CoordinateRepair`-Rasterkollision) 95.167/95.337 geheilt (**0,18 %**, siehe „Aktueller Ergebnisstand" oben für die volle Aufschlüsselung). `collinear-cleanup-failed` (1.692→5), `hole-closing-failed` (174→0) und `fixed-ring-invalid` (51→0) praktisch verschwunden. Verbleibend dominant: `ambiguous-edge-owners` (118, Datenqualität) und neu bei diesem Volumen sichtbar `rounded-triangle-collapsed` (27, nur teilweise durch Thema B abgedeckt) und `boundary-edge-not-splittable` (12). Die Release-**Performance**-Messung (Laufzeit/Allokationen) gegen `doc/PerformanceBaseline.md` steht weiterhin aus (aktueller Lauf: 56,65 s ohne `--obj`, kein direkter Baseline-Vergleich); eine Performanceoptimierung darf die 19/19-TestKlein-Baseline nicht verändern.
2. Die hohe Anzahl von 26 Ausgabe-Solids in TestKlein ist topologisch zulässig und verifiziert, kann aber bei Bedarf fachlich gegen die erwarteten Gebäude-/Nebengebäude-Komponenten geprüft werden. Solids dürfen nicht allein zur Reduktion der Anzahl zwangsweise verbunden werden.
3. Eigene gezielte Tests für tatsächlich ausgeführtes planares HoleClosing und den Ear-Clipping-Fallback ergänzen. Im aktuellen TestKlein-Lauf waren beide Zähler null.
4. Surface-Attribute, die geometrieabhängig sind, bei Merge, Split und Export fachlich behandeln. Derzeit gilt weiterhin die bewusst vereinbarte deterministische Survivor-Regel.
5. Quality-Codes, RepairActions und persistierte Diagnosedetails weiter an die CityGML Quality ADE angleichen.
6. Erst nach stabilen DDn-Messungen weitere Allokationsoptimierungen in Winding-Klassifikation, Boundary-Alignment und SurfaceExport angehen. Korrektheit und Transaktionalität haben Vorrang.
7. **Rasterkollision unabhängig berechneter Punkte -- Thema B, `CoordinateRepair`-Teil BEHOBEN (16. Juli 2026)**: `CoordinateRepair.TryRecalculateMultiPlanePoints` löste bisher für jeden Vertex unabhängig von allen anderen genau eine gerundete Endkoordinate auf -- zwei ORIGINAL verschiedene, korrekt nicht global deduplizierte Vertices (Abstand > `PointThreshold`) konnten dadurch unabhängig voneinander auf demselben Rasterpunkt landen (`DESNALK0q80024ux` Block 1: Vertex 6 wegen Mehrebenen-Zwang verschoben, landet exakt auf dem bereits stabilen Vertex 7; `DESNALK0q5001fDV` Block 11 Dreieck 267: analog, Dreieck kollabiert). Fix: neue Zweiphasen-Verarbeitung je Durchlauf. Phase 1 löst zuerst alle Vertices auf, deren UNVERÄNDERTE Position bereits alle Ebenen erfüllt (`IsStableWithoutMovement`, dieselbe Toleranzformel wie `ValidateAll`) und beansprucht sofort deren Rasterzelle in einer neuen, je Durchlauf geleerten `Dictionary<GridPointKey,int> claimedGridPoints`-Tabelle -- so gewinnen stabile Vertices IMMER gegen tatsächlich verschobene, unabhängig von der Verarbeitungsreihenfolge. Phase 2 löst die restlichen (echte Mehrebenen-Korrektur nötigen) Vertices wie bisher auf, aber `Consider` verwirft jetzt jeden Kandidaten, dessen Rasterzelle bereits einem ANDEREN Vertex gehört -- findet ein Vertex dadurch keinen freien gültigen Kandidaten, fällt er reguär in `failedVertices` und damit in den bereits bestehenden Ebenenlockerungs-Mechanismus (keine neue Fehlerkategorie). Verifiziert: beide Gebäude heilen jetzt vollständig, TestKlein weiterhin 19/19/26, 24/24 Tests in Debug und Release, `TestFehler` von 8/17 auf 10/17 verbessert, `rounded-ring-vertex-collision` und `rounded-triangle-collapsed` vollständig verschwunden, kein neuer Fehlertyp. **Bewusst NICHT Teil dieses Fixes:** der zweite in dieser Idee ursprünglich genannte Mechanismus, `SolidMesh.TryInsertSteinerPointOnEdge` (`SolidMesh.Constrain.cs`, Steiner-Punkt-Kollision beim Constrainen während `SurfaceMerge`) -- dort ist die Korrektur strukturell schwieriger (ein gefundener Kollisionsvertex liegt oft nicht neben der blockierenden Kante) und bereits durch das Sicherheitsnetz aus Punkt 1 (`SurfaceMerge.TryVerifyMergeKeepsMeshStitched`) vor stiller Korruption geschützt -- kein akuter Handlungsbedarf, bleibt offen.
8. **Ghost-Fächer-Verdrahtung bei Selbstberührung eines Rings am selben Vertex** -- BEHOBEN (16. Juli 2026, siehe Nutzer-Klarstellung im Abschnitt „Stitching und Orientierung"): `StitchingAndBoundaryAlignment|fixed-ring-invalid` (`TestFehler`-Beispiele `DESNALK0q5003MFp`, `DESNALK0q5003Jki`) entstand bereits VOR dem ersten `Stitching.TryStitchAll`-Aufruf, direkt in `SurfaceIngest.TryIngestAll`. Ursache war `SplitDisconnectedPatches`: es teilte Dreiecke rein über reale Kanten-Adjazenz in Komponenten auf, ohne zu prüfen, ob ein einzelner Rand-Ring (Außenrand, Loch-Rand oder Selbstberührung -- fachlich derselbe Fall) über mehrere dieser Komponenten hinwegläuft (Sanduhr-Form: zwei Dreiecksgruppen berühren sich nur an einem Vertex). `DistributeRingStarts` wies den ganzen Ring dem Ursprungsblock zu, während die Reassign-Schleife die Dreiecke der anderen Ringhälfte einem neuen Patch zuschlug -- der Ring blieb über zwei Blöcke verteilt. Fix: neue Methode `MergeComponentsSharingARing` (`SurfaceIngest.cs`), vereinigt vor dem Split-Entscheid per Union-Find alle Komponenten, die derselbe `BoundaryRingStarts`-Ringkette berührt (Ring-Walk via `NextBoundaryHalfEdge`, an dieser Stelle noch unveraendert gueltig, da vor jeder Eigentuemer-Umhaengung). Verifiziert: `fixed-ring-invalid` vollständig verschwunden, TestKlein weiterhin 19/19/26, 24/24 Tests, keine neuen Fehlertypen -- die beiden betroffenen Gebäude scheitern jetzt an separaten, phasenkorrekten Folgefehlern (`orientation-conflict`, `rounded-ring-vertex-collision`, siehe Punkt 9).
9. **`StitchingAndBoundaryAlignment|orientation-conflict` -- zurückgestellt** (Analyse 16. Juli 2026, Nutzer-Entscheidung: erst andere Fehlerursachen weiterbearbeiten): Bei `DESNALK0pF001hms` (Wurzel Ground=Block33) existiert ein ECHTER ungerader Zyklus in der Paritäts-Adjazenz: Pfad Ground→Block6(Wall,same=True)→Block27(Roof,same=True) verlangt `flip[27]=false`, Pfad Ground→Block1(Wall,same=False)→Block7(Wall,same=True)→Block27(Roof,same=False) verlangt `flip[27]=true`. Alle beteiligten Flächen sind geometrisch unauffällig (keine Koplanaritäts-Überlappung, `CanPair`s Ausschlusstest greift nicht). Das ist mathematisch kein BFS-Bug: Für eine korrekt orientierbare geschlossene 2-Mannigfaltigkeit darf ein solcher Zyklus bei KEINER Wurzelwahl existieren -- sieht nach einem echten Wicklungsfehler in den Rohdaten aus (eine Fläche relativ zu ihren Nachbarn falsch orientiert), nicht nach einem Pipeline-Bug wie die Punkte 1/8. Ein Fix wäre eine Konzeptänderung (Konfliktlösung/gezieltes Gegenteil-Flippen einer Kante statt striktem BFS-Abbruch) -- erheblich risikoreicher als die bisherigen Fixes, daher zurückgestellt.
10. **`StitchingAndBoundaryAlignment|unsafe-inserted-vertex-alias` -- Prüfung strukturell korrigiert (siehe Thema-A-Fix unten), `DESNALK0pF001guv` bleibt zu Recht ein Fehler**: Die Design-Frage aus der ursprünglichen Analyse ist geklärt: `SolidMesh.TryAliasVertices`/`HoleClosing.BlockHasAliasCollision` prüfen jetzt PRO DREIECK statt pro Block, ob zwei Ecken nach Alias-Auflösung identisch werden (echtes Kollabieren) statt jede Mehrfachreferenz im Block abzulehnen. Für `DESNALK0pF001guv` verifiziert: Block 24s Dreieck 248 hat NACH Auflösung tatsächlich zwei identische Ecken (`v=(24,27,52)` -> `resolved=(24,27,27)`) -- das ist eine ECHTE Degenerierung, keine blosse Selbstberührung. Die Ablehnung war und bleibt hier korrekt; die neue Prüfung ordnet sie nur präziser zu.
11. **Zwei `unexpected-exception`-Abstürze (`KeyNotFoundException`) -- BEHOBEN** (16. Juli 2026): Beide Fälle (`SurfaceMerge` bei `DESNALK0q5001czo`, `CollinearCleanup` bei `DESNALK0q5003LSG`) waren Instanzen derselben Fehlerklasse -- ein Halbkantenindex, der beim Zugriff auf `_gridPointOf` (Session-Rasterkoordinaten) ins Leere griff, weil er entweder ghost-adjazent war oder aus einer frueheren Sitzung stammte, nicht mehr in der aktuellen registriert. **(a)** `SolidMesh.TryInsertSteinerPointOnEdge` (`SolidMesh.Constrain.cs`): `blockingFixedEdge` wird in `GetTransversalsAndConstrainCollinear` VOR den anschliessenden Flips (`TryClearSegmentPath`/`EnforceDelaunay` in `TryConstrainSegmentCore`) ermittelt -- diese Flips koennen die lokale Topologie so veraendern, dass die urspruenglich rein interne blockierende Kante beim tatsaechlichen Steiner-Einfuegeversuch bereits an ein Ghost-Dreieck grenzt (`_gridPointOf[GhostVertex]` existiert nie). Fix: expliziter Ghost-Check von `blockingEdge`/dessen Twin direkt zu Beginn, Rueckgabe `false` statt Zugriff (derselbe Grundsatz wie der bestehende `redirectEdge`-Ghost-Check weiter unten in derselben Methode). **(b)** `SolidMesh.FlipSide` ueber `EnforceDelaunay`: `_delaunayQueue`/`_delaunayQueued` wurden in `BeginInsertionSession` NIE geleert (anders als `_vertexIncident`/`_gridPointOf`) -- ein vorzeitiger Abbruch einer frueheren Sitzung (z. B. durch Fall (a), bevor dessen Fix existierte) konnte Eintraege zuruecklassen, deren Halbkantenindizes nach mesh-weitem Slot-Recycling in der NAECHSTEN Sitzung auf noch nicht registrierte Vertices zeigten. Fix: `_delaunayQueue.Clear(); _delaunayQueued.Clear();` in `BeginInsertionSession` ergaenzt. Verifiziert: beide Gebaeude heilen jetzt vollstaendig (0 Fehler in beiden Phasen), TestKlein weiterhin 19/19/26, 24/24 Tests, keine neuen Fehlertypen in `TestFehler` (11 statt 13 offene Faelle, exakte Restsumme stimmt).
12. **`SurfaceIngest|segment-constraint-failed` bei `DESNALK0pc002jyp` -- vermutlich echter Geometrie-Grenzfall, kein Bug** (Analyse 16. Juli 2026): `TryInsertSteinerPointOnEdge` lehnt mit `signAvc=-1` ab (echte Fehlorientierung nach Rundung). Auffällig: der Eckpunkt `c` der blockierenden Kante ist identisch mit dem eigenen `source`-Vertex des Constrain-Aufrufs -- die Rundung drückt den Schnittpunkt exakt an der Quell-Ecke auf die falsche Seite, typisch für ein extrem duennes/degeneriertes Dreieck nahe dieser Ecke. Der Code dokumentiert diesen Ablehnungsfall bereits explizit als beabsichtigt ("echt falsche Orientierung -- keine Rundungsreparatur möglich"). Nicht weiter verfolgt; ähnliche Kategorie wie `orientation-conflict` (Punkt 9) -- echter geometrischer Grenzfall, keine Pipeline-Korrektur ohne Risiko stiller Fehlkorrektur.
13. **`SurfaceExport|rounded-ring-vertex-collision` (Selbstberührungsfall) -- BEHOBEN**: `TryCollectExportRing` (`SurfaceExport.cs`) lehnt nur noch ab, wenn zwei UNMITTELBAR AUFEINANDERFOLGENDE Ringpositionen denselben Punkt ergeben (echte Nullkante), nicht mehr bei jeder Wiederholung im Ring. Ein Ring darf sich an einem Punkt selbst berühren (Loch berührt Außenrand, oder Selbstberührung), ohne in mehrere Komponenten zu zerfallen. `DESNALK0q5003Jki` heilt seitdem vollständig.
14. **`StitchingAndBoundaryAlignment|boundary-edge-not-splittable` -- Kernursache BEHOBEN, `DESNALK0q5003JVI` scheitert an separatem, unabhängigem Grenzfall**: `SolidMesh.TryGetBoundarySplitData`s pauschale Ablehnung ("Vertex bereits anderswo im Block verwendet") ist entfernt; die bereits vorhandene Determinanten-Prüfung (zwei neue lokale Dreiecke müssen gültig orientiert sein) reicht aus, da Mehrfachreferenz an sich unbedenklich ist. Für `DESNALK0q5003JVI` verifiziert: Der Fall scheitert jetzt an einer ANDEREN, bereits vorher lauernden Bedingung -- exakte Kollinearität (`signRight=0`) beim Split, ein Sonderfall, der (anders als in `TryInsertSteinerPointOnEdge`) hier keine Umleitungslogik hat. Kein Bug im Sinne dieses Themas mehr, aber ein separater, kleinerer offener Punkt (kollineare Splitpunkte werden nicht auf die Nachbarkante umgeleitet).
15. **`SurfaceExport|interior-ring-without-exterior` -- BEHOBEN**: `FindSmallestContainingExterior` (`SurfaceExport.cs`) prüft jetzt zuerst, ob ein Loch-Ring-Punkt exakt einen Außenring-Vertex trifft (dann ist die Berührung selbst die Zugehörigkeit, kein Ray-Cast nötig) und testet bei Bedarf ALLE Loch-Punkte statt nur `Points[0]` per Ray-Cast. `DESNALK0pF001fx3` heilt seitdem vollständig.
16. **`StitchingAndBoundaryAlignment|ambiguous-edge-owners` (2 Fälle) -- vermutlich echte Datenqualität, kein Pipeline-Bug** (Analyse 16. Juli 2026, aus vorheriger Sitzung übernommen): `DESNALK02DN00082` zeigt eine Kante mit 5 Eigentümern (Roof + 4 Wall-Flächen), `DESNALK0q5003Jgt` eine Kante mit 4 Eigentümern, ALLE in identischer Richtung (untypisch für echte Nachbarflächen, die eine gemeinsame Kante entgegengesetzt durchlaufen). Deutet auf sich überlappende/duplizierte Wall-Surfaces in den Rohdaten hin, nicht auf einen Healer-Defekt. Nicht weiter vertieft.
17. **`SurfaceExport|rounded-triangle-collapsed` (27 Fälle in `DDn`) -- Fix versucht und wieder VERWORFEN (16. Juli 2026)**: Ansatz war, `CoordinateRepair.TryRecalculateMultiPlanePoints` nach erfolgreicher Vertexauflösung zusätzlich alle realen CDT-Dreiecke auf Kollaps zu prüfen (dasselbe Kriterium wie `SurfaceExport.TryAddTriangulatedSurface`) und im Kollapsfall denselben Lockerungsmechanismus wie bei `failedVertices` auszulösen. Ergebnis im vollen `DDn`-Lauf: `rounded-triangle-collapsed` verschwand zwar vollständig, aber `CoordinateRepair|coordinate-repair-failed` erschien mit **32** (statt der erwarteten ~27) Fällen, und die Gesamtfehlerzahl stieg von 170 auf 175. Ursache doppelt verifiziert: (a) Per-Gebäude-Trace (`DESNALK0q80044i0`) zeigt, dass das Lockern JEDES an den drei Eckpunkten beteiligten Blocks (Roof, Ground, mehrere Wall) die Dreiecksdegenerierung nicht auflöst -- der Guard läuft bis zum Anschlag durch, ohne dass sich etwas ändert. Diese Fälle sind also echte, durch Lockerung nicht behebbare geometrische Degenerationen (extrem schmale Sliver in den Rohdaten), keine Rasterkollision im Sinne von Thema B. (b) Vergleich der Fehlerlisten alt/neu (Building-IDs per SQLite-Query aus beiden `BuildingParts.db`-Ständen) zeigt exakt 5 NEUE Regressionsfälle (`DESNALK0q8006U4R`, `DESNALK0q8006SX5`, `DESNALK0pc002ixx`, `DESNALK0pc002h7z`, `DESNALK0q80044i0`), die vorher `IsValid=1` ohne jede Fehlermeldung waren. Wurzelursache: `TryAddPolygonSurfaces` (`SurfaceExport.cs`) validiert bei normalen, NICHT gelockerten Polygon-Blöcken nur den exportierten Rand-RING, niemals die interne CDT-Triangulierung -- ein Sliver-Dreieck im Inneren eines sonst unauffälligen Roof/Ground-Polygons ist für den tatsächlichen Export irrelevant. Der neue Check hat aber pauschal ALLE Dreiecke aller Blöcke geprüft, unabhängig vom späteren Exportpfad, und dadurch auf für den Export bedeutungslosen Interieur-Slivern eine Lockerung erzwungen, die bei diesen 5 Gebäuden zu einem echten neuen Fehlschlag führte. Fix vollständig zurückgenommen (`git checkout -- CityGmlHealer/Healing/CoordinateRepair.cs`, zurück auf Commit `fc9e1ba`-Stand), 24/24 Tests in Debug und Release erneut bestätigt. `rounded-triangle-collapsed` bleibt damit ein bewusst offener, empirisch bestätigt nicht durch Lockerung behebbarer Grenzfall -- ähnliche Kategorie wie `orientation-conflict` (Punkt 9) und `segment-constraint-failed` (Punkt 12). Eine korrekte Lösung müsste die Degenerierungsprüfung auf den tatsächlichen Exportpfad beschränken (Rand-Ring bei Polygon-Export, volle Triangulierung nur bei bereits/zukünftig `ExportAsTriangles`-Blöcken) -- als Idee hier vermerkt, aber nicht umgesetzt, da der Aufwand für einen Fehleranteil von aktuell nur 27/95.337 (0,028 %) nicht mehr im Verhältnis zum Risiko steht.

18. **Solid-Validierungs-Invarianten 1/2/3/5 implementiert, decken 2.077 bisher unentdeckte reale Exportdefekte in `DDn` auf -- Root-Cause-Fixes bewusst NICHT Teil dieser Sitzung** (16. Juli 2026, Nutzer-Priorität): `CityGmlHealer/Export/SolidValidation.cs` prüft seitdem water-tight (1), Orientierung (2), Planarität (3) und Solid-Überlappung (5) hart scheiternd auf dem EXPORTIERTEN `BuildingPart[]`-Ergebnis. Zwei Implementierungsfehler unterwegs gefunden und behoben: (a) die Planaritätsprüfung nutzte zunächst einen Newell-Normalen-Schätzer statt einer echten Kleinste-Quadrate-Ebene (`PlaneFit.TryHorizontal/TryVertical/TryGeneral`, dieselbe Methode wie beim internen Fitten) -- bei mehrere Meter großen Flächen reichte schon eine minimale Normalenabweichung, um die enge Rundungstoleranz (`sqrt(3)/2 * DecimalsThreshold ≈ 0,00087`) zu sprengen, obwohl die Fläche tatsächlich eben war (Fund an `DESNALK0q80047Pv`, TestKlein); zusätzlich spannte die erste Fassung den Punktbereich einer Surface MIT Löchern als einen einzigen zyklischen Ring auf (Außenring gefolgt von Lochring), was Phantomkanten zwischen letztem Loch- und erstem Außenringpunkt erzeugte. (b) die Überlappungsprüfung (Invariante 5) triangulierte Polygon-Außenringe zunächst naiv per Fan (Dreiecke ab Punkt 0) -- bei KONKAVEN Grundrissen (Haupthaus mit Anbau, genau der Fall mit mehreren Solid-Komponenten) erzeugte das Phantom-Dreiecke außerhalb der echten Fläche und damit falsch-positive Überlappungen (Funde an `DESNALK0pF001iMM`, `DESNALK0pF001iaq`, TestKlein); behoben durch echtes Ohrabschneiden (2D-Projektion auf die dominante Koordinatenebene wie `VectorExtensions.CalculatePolygonArea`). Zusätzlich erwies sich ein einzelner Ray-Cast als numerisch instabil an Kanten/Ecken des Zieldreiecksnetzes (bei tatsächlich nur BERÜHRENDEN Solids lieferten einzelne Strahlrichtungen inkonsistente Kreuzungsparität) -- behoben durch fünf fest verdrahtete, unterschiedliche Strahlrichtungen mit Einstimmigkeitspflicht (nur wenn ALLE Richtungen "innen" melden, gilt ein Punkt als echt innerhalb). Nach beiden Fixes heilen alle TestKlein-Fälle außer zwei GENUINE, händisch mit dem Analyzer verifizierte Defekte: `DESNALK0pF001g4s` (zwei Dreiecke derselben triangulierten Wandfläche teilen ihre gemeinsame Diagonale in identischer statt entgegengesetzter Richtung -- echter Orientierungsfehler, vermutlich aus CDT/Export-Dreiecksreihenfolge) und `DESNALK0q80044Y6` (Flächenschwerpunkt eines Solids liegt gemäß allen fünf Strahlrichtungen einstimmig echt innerhalb des Nachbar-Solids -- echte Volumenüberlappung, bbox-Überlappung auf allen drei Achsen bestätigt). `Test-CityGmlHealer.ps1`-Defaults auf die neue Baseline (17/19 geheilt, 21 Solids, siehe „Aktueller Ergebnisstand") aktualisiert. Voller `DDn`-Lauf (DEBUG-Build, da `SolidValidation` `#if DEBUG` ist) bestätigt: 2.077 neue Funde (`solid-surface-not-planar` 1.251, `solid-orientation-conflict` 778, `solid-components-overlap` 31, `solid-not-watertight` 17), alle acht vorher bekannten Fehlerursachen exakt unverändert (170, keine Regression durch den Building-Anchor-Umbau). **Bewusst NICHT Teil dieser Sitzung:** die Root-Cause-Analyse und Behebung dieser 2.077 Funde selbst -- der Auftrag war die Invarianten-Prüfung zu implementieren, nicht die dadurch aufgedeckten Pipeline-Bugs zu beheben. Naheliegender nächster Schritt (nicht begonnen): einen kuratierten `TestFehler`-artigen Datensatz aus einer Stichprobe der `solid-surface-not-planar`/`solid-orientation-conflict`-Fälle bauen, analog zum bestehenden `TestFehler`-Workflow.

19. **`solid-orientation-conflict` (778 Fälle) -- BEHOBEN, vollständig auf 0 (17. Juli 2026, Nutzer-Rückfrage "warum werden beim Export überhaupt Dreiecke verändert?")**: siehe „Aktueller Ergebnisstand" für die volle Root-Cause-Analyse (`SurfaceExport.TryAddTriangulatedSurface`s Windungskorrektur pro Dreieck gegen die eine gemittelte `block.Plane.Normal` warf die vom Mesh bereits konsistent etablierte Windung durcheinander). Ersatzlos entfernt, `DDn` bestätigt 778 → 0.
20. **`solid-surface-not-planar` (1.285 Fälle) -- vollständig BEHOBEN, 17. Juli 2026**: siehe „Aktueller Ergebnisstand" für die volle Root-Cause-Analyse und beide Fix-Schritte (Dreiecks-Ausnahme für 3-Punkt-Außenringe; danach Minimax- statt Kleinste-Quadrate-Ebene für den Maximalabstands-Toleranztest). `DDn`: 1.285 → 0.

## Synthese: Thema A "Selbstberührung an geteilten Vertices" -- STRUKTURELL BEHOBEN (16. Juli 2026)

Nutzer-Vorgabe: topologisch ist ein Rand ein Rand, ob aussen oder innen -- eine Flaeche kann
mehrere Randreferenzen haben, und eine einzelne Beruehrung zwischen zwei Raendern (Loch-Aussenrand,
Loch-Loch, Ring-Selbstberuehrung) ist eine zulaessige Verbindung, die das Polygon NICHT in mehrere
Komponenten zerfallen laesst -- das loest der Winding-Number-Algorithmus bereits korrekt auf
(bewiesen in Punkt 8). Vier nachgelagerte Stellen behandelten eine Mehrfachberuehrung dennoch als
generischen Gefahrenfall:

1. `SolidMesh.TryAliasVertices` + `HoleClosing.BlockHasAliasCollision`: Pruefung von "irgendeine
   Wiederholung im Block" auf "zwei Ecken DESSELBEN Dreiecks werden nach Aufloesung identisch"
   umgestellt -- die einzige tatsaechliche Degenerierung (eine kollabierende Kante zeigt sich
   zwangslaeufig in jedem Dreieck, das sie besitzt, die Pro-Dreieck-Pruefung deckt das automatisch
   ab).
2. `SolidMesh.TryGetBoundarySplitData`: die pauschale "Vertex bereits anderswo im Block verwendet"-
   Ablehnung entfernt; die bestehende Determinanten-Pruefung der beiden neuen lokalen Dreiecke
   reicht bereits aus.
3. `SurfaceExport.TryCollectExportRing`: von "jede Wiederholung im Ring" auf "nur unmittelbar
   aufeinanderfolgende Ringpositionen" umgestellt (echte Nullkante vs. legitime Selbstberuehrung).
4. `SurfaceExport.FindSmallestContainingExterior`: prueft zuerst auf exakte Vertex-Beruehrung
   zwischen Loch- und Aussenring (die Beruehrung IST die Zugehoerigkeit), testet sonst ALLE
   Loch-Punkte statt nur den ersten per Ray-Cast.

**Ergebnis:** `DESNALK0q5003Jki` und `DESNALK0pF001fx3` heilen seitdem vollstaendig.
`DESNALK0pF001guv` (Alias) und `DESNALK0q5003JVI` (Boundary-Split) bleiben Fehler, aber jetzt aus
verifiziert ECHTEN, unabhaengigen Gruenden (Dreieck 248 kollabiert tatsaechlich; JVI scheitert an
exakter Kollinearitaet ohne Umleitungslogik) -- kein Bug im Sinne dieses Themas mehr. `TestFehler`
verbessert von 6/17 auf 8/17 geheilt, kein neuer Fehlertyp, TestKlein weiterhin 19/19/26, 24/24 Tests
in Debug und Release.

**Thema B -- Rasterkollision unabhaengig berechneter Punkte** (Punkt 7): der `CoordinateRepair`-Teil
(2 von 3 bestaetigten Instanzen) ist BEHOBEN (16. Juli 2026, zweiphasige Verarbeitung mit globaler
Rasterbelegung je Durchlauf, siehe Punkt 7 fuer Details). Die dritte Instanz (Steiner-Snap beim
Constrainen in `SolidMesh.TryInsertSteinerPointOnEdge`, genutzt von `SurfaceMerge`) bleibt bewusst
offen -- strukturell schwieriger und bereits durch das Sicherheitsnetz aus Punkt 1 vor stiller
Korruption geschuetzt, kein akuter Handlungsbedarf.

Thema A war eine einheitliche "ist diese Mehrfachberuehrung sicher?"-Pruefung, die sich auf die in
Punkt 8 etablierte Ghost-Faecher-Logik stuetzt; Thema B war eine gemeinsame
Rueckwaerts-Rasterlookup-Loesung je Sitzung/Durchlauf. Beide waren grundlegende,
mehrphasenuebergreifende Designfragen -- kein Quick-Fix wie die Punkte 1/8/11, aber beide jetzt fuer
ihre jeweils dringendsten Instanzen umgesetzt.

## Relevante Einstiegspunkte

- CLI und Produktionspfad: `citygml2sqlite/Program.cs`
- Pipeline: `CityGmlHealer/Healer.cs`
- Deduplizierung und Plane-Vorbereitung: `CityGmlHealer/Healing/InitialGeometry.cs`
- Winding-CDT: `CityGmlHealer/Healing/SurfaceIngest.cs`
- Solid-Komponenten und Orientierung: `CityGmlHealer/Healing/Stitching.cs`
- Boundary-Alignment und Lochschluss: `CityGmlHealer/Healing/HoleClosing.cs`
- Winding-Merge: `CityGmlHealer/Healing/SurfaceMerge.cs`
- Solidweite Vereinfachung: `CityGmlHealer/Healing/CollinearCleanup.cs`
- Endkoordinaten: `CityGmlHealer/Healing/CoordinateRepair.cs`
- DTO-Export: `CityGmlHealer/Export/SurfaceExport.cs`
- Gemeinsames Netz: `CityGmlHealer/Mesh/SolidMesh*.cs`
- Benchmark: `tools/Test-CityGmlHealer.ps1`
- Messhistorie: `doc/PerformanceBaseline.md`

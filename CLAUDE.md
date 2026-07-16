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

1. **Water-tight (geschlossene Hülle):** Jede innere Kante des exportierten Solids muss exakt zwei anliegende Flächen besitzen. Offene Randkanten zeigen ein Loch an und machen das Solid ungültig.
2. **Konsistente Orientierung:** Alle Flächennormalen müssen konsistent nach außen zeigen (outward-facing). Orientierungsverstöße sind in `HealerDiagnostics` zu zählen.
3. **Planarität der Polygon-Surfaces:** Jede Surface mit `SurfaceGeometry.GeometryType == GeometryType.Polygon` muss eben sein. Der maximal zulässige Abstand eines Punktes von der Regressionsebene beträgt `maxRoundingOffset = sqrt(3) / 2 * Precision.DecimalsThreshold`. Surfaces mit `GeometryType.TriangulatedSurface` dürfen je `PosList` (= Dreieck) eine eigene Ebene haben — diese wird bei Bedarf aus den drei Eckpunkten berechnet.
4. **Zusammenhängende Surface-Komponenten (Export-Pflicht):** Eine Surface im Ausgabe-BuildingPart darf beim Export **nur aus einer einzigen zusammenhängenden Komponente** bestehen — entweder einem `SurfaceGeometry` mit `GeometryType.Polygon` (ein Außenring + ggf. Löcher) oder einem `SurfaceGeometry` mit `GeometryType.TriangulatedSurface` (alle realen CDT-Dreiecke EINES `SurfaceBlock`s als PosList-Liste, nicht als einzelne Polygone). Sind nach der Heilung mehrere nicht zusammenhängende Komponenten einer semantischen Surface vorhanden (mehrere `SurfaceBlock`s mit demselben `SourceSurfaceIndex`, oder mehrere unabhängige Außenringe innerhalb eines Blocks), **erzeugt `SurfaceExport` eine neue eigenständige Surface je Komponente**. Surface-/Geometrie-ID und Attribute der Ursprungs-Surface werden auf die erste Komponente übertragen; weitere Surfaces erhalten eine `__component_n`-Ableitung beider IDs, denselben Typ und **keine** Attribute.
5. **Keine räumliche Überlappung zwischen Solid-Komponenten:** Zerfällt ein eingelesenes BuildingPart in mehrere getrennte Solid-Komponenten, **dürfen sich diese räumlich nicht überlappen**. Diese Bedingung ist im DEBUG-Build nach dem `SurfaceExport` zu prüfen und ein Verstoß in `HealerDiagnostics` zu protokollieren. Zwei Solids dürfen sich Randflächen (gemeinsame Grenzflächen) teilen, aber kein Volumen des einen darf im Inneren des anderen liegen.

## Aktueller Ergebnisstand (Stand: 16. Juli 2026)

- 14 Buildings, 19 Eingabe-BuildingParts, 19 erfolgreich geheilte BuildingParts, 0 fehlgeschlagene BuildingParts.
- 26 valide Ausgabe-Solids, SQLite-Verifikation erfolgreich (508 Surfaces, davon 55 trianguliert; 748 PosLists).
- 24 von 24 MSTest-Regressionsprüfungen erfolgreich (Debug und Release, x64).
- Reproduzierbarer Lauf: `.\tools\Test-CityGmlHealer.ps1 -TestDataPath 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein'`
- Parameter des verifizierten Release-Laufs: `decimals=3`, `point-threshold=0.05`, `plane-threshold=0.02`, Funktionen `1000,1100,9998`.
- Seit 15. Juli 2026 zusätzlich umgesetzt: Solid-Validierungs-Invariante 4 wird jetzt tatsächlich erzwungen (`SurfaceExport` erzeugt je nicht zusammenhängender Komponente eine eigene Surface statt einer Multi-Polygon-Surface). `SurfaceGeometry` ersetzt das alte `Polygon[]`-Modell (eine Geometrie je Surface); das frühere `IsTriangulated`-Bool wurde noch am selben Tag durch das erweiterbare `GeometryType`-Enum ersetzt und `LinearRing` in `PosList` umbenannt (kein Ring mehr, sondern auch Dreieck). SQL-Schema entsprechend dreistufig `Surfaces` → `SurfaceGeometries` (mit `GeometryTypeId`-Lookup) → `PosLists`, keine eigene `Polygons`-Tabelle mehr. OBJ-Analyseausgabe ist per `--obj` jetzt optional (Default aus). `doc/DevelopmentHandoff.md` wurde entfernt, da vollständig in dieser Datei aufgegangen.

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

## Empirisch nicht beobachtete Fehlerfälle

- `Restitching | open-boundaries-remain` (`Healer.cs:176`, ausgelöst wenn nach `HoleClosing` und
  erneutem `Stitching.TryStitchAll` weiterhin offene Randkanten übrig bleiben — der Fall einer nur
  teilweise mit dem Solid verbundenen Fläche): trat weder in `TestKlein` (0/19) noch in `DDn`
  (0 von 2.113 Fehlern über 95.337 reale BuildingParts, Stand 16. Juli 2026) auf. Bleibt bewusst ein
  Hard-Failure des gesamten BuildingParts; ohne realen Beleg wird dafür keine Verwerf-/Toleranz-Logik
  gebaut. Bei künftigen Datensätzen mit anderem Fehlerprofil erneut über `--metrics` prüfen
  (`HealingFailures`-Eintrag mit `Phase=Restitching`, `Reason=open-boundaries-remain`), bevor diese
  Einschätzung revidiert wird.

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

1. Fehlerprofil auf `DDn` inzwischen gemessen (16. Juli 2026): 93.224 von 95.337 BuildingParts geheilt (2,22 % Fehlerquote, deutlich besser als die alte 15.-Juli-Baseline mit 20,9 %). Dominante Fehlerursachen: `CollinearCleanup|collinear-cleanup-failed` (1.692), `HoleClosing|hole-closing-failed` (174), `StitchingAndBoundaryAlignment|ambiguous-edge-owners` (114). Die Release-**Performance**-Messung (Laufzeit/Allokationen) gegen `doc/PerformanceBaseline.md` steht noch aus; eine Performanceoptimierung darf die 19/19-TestKlein-Baseline nicht verändern.
2. Die hohe Anzahl von 26 Ausgabe-Solids in TestKlein ist topologisch zulässig und verifiziert, kann aber bei Bedarf fachlich gegen die erwarteten Gebäude-/Nebengebäude-Komponenten geprüft werden. Solids dürfen nicht allein zur Reduktion der Anzahl zwangsweise verbunden werden.
3. Eigene gezielte Tests für tatsächlich ausgeführtes planares HoleClosing und den Ear-Clipping-Fallback ergänzen. Im aktuellen TestKlein-Lauf waren beide Zähler null.
4. Surface-Attribute, die geometrieabhängig sind, bei Merge, Split und Export fachlich behandeln. Derzeit gilt weiterhin die bewusst vereinbarte deterministische Survivor-Regel.
5. Quality-Codes, RepairActions und persistierte Diagnosedetails weiter an die CityGML Quality ADE angleichen.
6. Erst nach stabilen DDn-Messungen weitere Allokationsoptimierungen in Winding-Klassifikation, Boundary-Alignment und SurfaceExport angehen. Korrektheit und Transaktionalität haben Vorrang.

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

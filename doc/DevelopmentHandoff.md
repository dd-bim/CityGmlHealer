# Entwicklungsübergabe CityGmlHealer

Stand: 15. Juli 2026

Branch: `main`
Fachlicher Ausgangs-Commit: `720a3a3 Restore winding-based surface healing`

Diese Datei hält den verbindlichen Entwicklungsstand und die während des Umbaus getroffenen
Entscheidungen fest. Sie ist als Einstieg für eine spätere Codex-Session gedacht. Für gemessene
Performancewerte und die historische Optimierungsfolge gilt zusätzlich `PerformanceBaseline.md`.

## Aktueller Ergebnisstand

Der große Umbau der Healer-Pipeline ist fachlich abgeschlossen. Der kleine Korrektheitsbenchmark
`TestKlein` erreicht erstmals das gesetzte Ziel:

- 14 Buildings
- 19 Eingabe-BuildingParts
- 19 erfolgreich geheilte BuildingParts
- 0 fehlgeschlagene BuildingParts
- 26 valide Ausgabe-Solids
- SQLite-Verifikation erfolgreich
- 22 von 22 MSTest-Regressionsprüfungen erfolgreich, jeweils Debug und Release auf x64

Der reproduzierbare Lauf ist:

```powershell
.\tools\Test-CityGmlHealer.ps1 `
  -TestDataPath 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein'
```

Die zuletzt zusätzlich geprüfte Release-Ausführung verwendete `.NET 10`, `x64`, `decimals=3`,
`point-threshold=0.05`, `plane-threshold=0.02` und die Funktionen `1000,1100,9998`. Ergebnis:
19/19 geheilt, 26 Solids, Datenbankprüfung OK.

## Nicht verhandelbare Geometrie-Invarianten

Diese Bedingungen waren die Grundlage des Umbaus und dürfen bei späteren Optimierungen nicht
stillschweigend aufgeweicht werden:

1. `BuildingPart.Points` bleibt die unveränderte Originalkoordinatenquelle. Originalpunkte werden
   nicht gemittelt, projiziert, gerundet oder durch einen Repräsentanten ersetzt.
2. Die einzige allgemeine geometrische Deduplizierung läuft global in 3D zu Beginn. Ihr Ergebnis
   sind ausschließlich virtuelle Vertex-IDs und Mitgliedschaften. Der kleinste Index ist keine
   geometrische Repräsentantenkoordinate.
3. Die in `SolidMesh` gespeicherten Suchpunkte dürfen Mittelwerte zur robusten Suche verwenden. Sie
   sind keine Ausgabe- oder Originalkoordinaten.
4. Alle folgenden Healer-Schritte arbeiten über globale virtuelle Vertex-Indizes. Die Beziehung zu
   den Originalpunkten bleibt über `VertexMap`, `OriginalPointOfVertex`, `PlaneFitGroup` und Bitsets
   erhalten.
5. Punkte werden relativ zum unveränderten `BuildingPart.Anchor` gespeichert. Der Anchor ist die
   Bounding-Box-Mitte der tatsächlich behaltenen Importpunkte und wird nicht auf das Dezimalraster
   gerundet.
6. Lokale Ebenensysteme verwenden die Projektion des BuildingPart-Ursprungs, also des auf den Anchor
   reduzierten Punkts `(0,0,0)`, als stabilen Bezug.
7. Eine physische Kante ist im Dreiecksnetz über den gegenüberliegenden Vertex adressiert. Der Twin
   ist der gespiegelte Halfedge. Änderungen an Navigation oder Triangulation müssen diese Konvention
   einhalten.
8. Der Ghost-Vertex steht in jedem Ghost-Dreieck ausschließlich an Ecke 2. Ghost-Fächer modellieren
   Außenbereiche und Polygonlöcher, ohne diese topologisch zu vermischen.
9. Mutationen, die mehrere Surfaces oder das Solid betreffen, müssen vor dem Commit vollständig
   validiert werden. Ein fehlgeschlagener Zwischenschritt darf kein teilweise verändertes Modell
   hinterlassen.
10. Unterschiedliche Solid-Komponenten eines BuildingParts dürfen beim Stitching, Boundary-
    Alignment, HoleClosing oder Merge nicht versehentlich verbunden werden.

## Verbindliche Pipeline

Die Reihenfolge in `Healer.Heal` ist fachlich gesetzt:

1. `InitialGeometry`: globale 3D-Deduplizierung und Plane-Fit.
2. `SurfaceIngest`: unabhängige CDT jeder Surface mit gerichteter Winding-Klassifikation.
3. `StitchingAndBoundaryAlignment`: Solid-Komponenten, Orientierung und kollineare
   Randsegmentierungen bestimmen.
4. `HoleClosing`: verbleibende echte Löcher schließen, planar als Surface oder nicht-planar über
   Ear-Clipping-Dreiecke.
5. `Restitching`: nur nach tatsächlich erzeugten Lochflächen.
6. `SurfaceMerge`: direkt benachbarte kompatible Surfaces prüfen und vollständig neu triangulieren.
7. `CollinearCleanup`: entbehrliche Solidkanten-Vertices entfernen und betroffene Surfaces
   transaktional neu triangulieren.
8. `CoordinateRepair`: je virtueller Vertex-ID genau eine gerundete Endkoordinate bestimmen.
9. `SurfaceExport`: nach Solid-Komponenten gruppierte BuildingParts erzeugen.

Ein früherer separater `OverlapResolution`-Schritt ist nicht wieder einzuführen. Überlappungen und
Orientierungsfehler innerhalb einer Surface sind Aufgabe der initialen Winding-CDT; Überlappungen
beim Merge werden ebenfalls durch die Winding-Union behandelt.

## Winding- und Surface-Semantik

- Die CDT-Klassifikation verwendet ausschließlich gerichtete Constraint-Kanten. Von Ghost-
  Dreiecken mit Winding 0 aus wird über das Netz propagiert; alle realen Dreiecke mit `W != 0`
  bleiben erhalten.
- Dadurch sind XML-Ringrollen, umgedrehte Ringe, Selbstüberschneidungen und überlagerte Bereiche
  keine Vorbedingung der Klassifikation. Der Test
  `SurfaceIngestTests.WindingClassificationUsesDirectedRingsInsteadOfXmlHierarchy` sichert dies ab.
- Mehrere nicht zusammenhängende Winding-Komponenten derselben Eingabe-Surface werden intern in
  getrennte `SurfaceBlock`s zerlegt. Das ist für ComponentId und Flip-Parität notwendig.
- Im selben Ausgabe-Solid werden diese Blöcke wieder zu einer semantischen CityGML-Surface mit
  mehreren Polygonen vereinigt. Mehrere Polygone pro Surface sind daher ausdrücklich erlaubt.
- Eingabedaten enthalten normalerweise ein Polygon pro Surface. Das interne und exportierte Modell
  bleibt absichtlich allgemeiner, damit Reparatur und Dreieckszerlegung keine Attribute verlieren.

## Boundary-Alignment und virtuelle Aliase

Kollineare Teilungen wie `A-C` gegenüber `A-B-C` werden nicht mehr durch eine Folge voneinander
abhängiger lokaler Kantensplits repariert. Stattdessen werden alle neuen Randconstraints gesammelt,
die betroffenen Surfaces vollständig als temporäre CDT neu aufgebaut und erst gemeinsam committed.

Ein besonderer Reparaturfall bleibt zulässig: Zwei global zunächst unterschiedliche virtuelle IDs
können nach Projektion auf eine betroffene Surface denselben `decimals`-Rasterpunkt belegen. Dann
dürfen ihre virtuellen Identitäten topologisch vereinigt werden, aber nur wenn:

- die Kollision beim validierten Boundary-Alignment entstanden ist,
- alle Surfaces, in denen die Vereinigung ein Dreieck oder einen Ring kollabieren könnte, zuvor neu
  trianguliert oder als vollständig degenerierter Patch entfernt wurden,
- die Aliasmenge gemeinsam validiert und transaktional angewendet wird,
- jede Surface ihre eigene Originalkoordinate über `OriginalPointOfVertex` behält.

Das ist keine zweite allgemeine Punktdeduplizierung und erzeugt keine neue Koordinate. Es ist eine
gezielte topologische Heilung bereits erkannter Solid-Randbeziehungen.

## Stitching und Orientierung

- Kanten werden nach ungeordneten globalen Vertex-Paaren gruppiert.
- Mehrdeutige Kanten mit mehr als zwei Eigentümern dürfen nur innerhalb bereits unabhängig
  bestimmbarer Shell-Komponenten paarweise aufgelöst werden.
- Ground-Surfaces sind die bevorzugten Orientierungswurzeln und dürfen nicht gespiegelt werden.
- Komponenten ohne Ground werden an einem eindeutig aufwärts orientierten Roof verankert. Andere
  Roof-Surfaces derselben Komponente dürfen durch die Parität dennoch gespiegelt werden.
- Ringnavigation erfolgt über die Real/Ghost-Topologie, nicht über ein globales
  `Origin -> Halfedge`-Dictionary. Dadurch dürfen mehrere Ringe denselben Vertex berühren.

## Merge-Bedingungen

- Es werden nur direkt benachbarte Surfaces geprüft; die alte fehleranfällige geometrische
  Vorfilterung bleibt entfernt.
- Reguläre Merges sind nur zwischen gleichen Surface-Typen erlaubt. Synthetische Lochflächen mit
  `SurfaceType.None` dürfen in einen semantischen Nachbarn eingehen und selbst entfallen.
- Attribute werden derzeit fachlich ignoriert. Bei zwei Original-Surfaces bleibt deterministisch
  die frühere `SourceSurfaceIndex`-Surface mit ID und Attributen erhalten.
- Entscheidend sind `PlaneThreshold` und die Outlier-Grenze je unabhängiger `PlaneFitGroup`, nicht
  nur über die Gesamtmenge aller Merge-Punkte.
- Für eine dreieckige Teil-Surface sind keine Plane-Fit-Outlier zulässig.
- Nach erfolgreichem Merge entfallen Naht und alte innere Triangulation vollständig. Die Union wird
  aus allen gerichteten Randconstraints per Winding neu trianguliert.
- Vertices dürfen durch den Merge entfallen, die Originalpunktquelle selbst jedoch nicht.

## CoordinateRepair und Export

- Am Ende existiert genau eine Endkoordinate je verwendeter virtueller Vertex-ID.
- Endkoordinaten liegen bereits auf dem durch `Precision.Decimals` festgelegten Raster.
- Höchstens drei aktive Ebenen werden direkt geschnitten. Der Kandidat muss anschließend innerhalb
  der Rundungstoleranz aller weiterhin verbindlichen Ebenen liegen.
- Nicht gemeinsam erfüllbare Ebenenzwänge werden deterministisch gelockert: billige Dreiecke zuerst,
  danach synthetische Flächen, Roof, Ground und zuletzt Wall; innerhalb einer Klasse nach Fläche.
- Eine gelockerte nicht-dreieckige Surface wird als mehrere Dreieckspolygone derselben semantischen
  Surface exportiert. Surface-ID, Typ und Attribute bleiben erhalten.
- Ein solches Dreieck wird anhand seiner echten 3D-Fläche validiert. Die gelockerte alte
  Surface-Ebene darf nicht erneut als Planaritätsbedingung missbraucht werden; sie dient nur noch als
  Orientierungshinweis.
- In SQLite darf ein Building nur dann valid sein, wenn alle seine BuildingParts vollständig aus
  validen Solids bestehen. Bei einem Fehler wird der Pfad bis zur Fehlerquelle invalid geschrieben;
  valide Nebenpfade des invaliden Buildings dürfen entfallen.

## Importbedingungen

- CityGML-Versionsnummern sind für den Domänenpfad nicht fachlich relevant; der Reader arbeitet
  soweit möglich über lokale Namen und unterstützt die getesteten Building-Namespaces 1.0, 2.0 und
  3.0.
- Bei einer toleranznahen Ringabschlusskoordinate wird nur die letzte Wiederholung entfernt. Die
  erste Originalkoordinate wird niemals mit ihr gemittelt.
- Die BoundingBox wird danach aus den tatsächlich gespeicherten Punkten neu berechnet, damit die
  verworfene Schlusskoordinate weder Anchor noch lokale Systeme beeinflusst.

## Fehler- und Qualitätsmodell

- Fehlerpfade verwenden `Try...(..., out ...)` und strukturierte Gründe statt Exceptions als
  regulären Kontrollfluss.
- Healing-Ergebnisse enthalten Phase, Grund, Geometrieziel und Parameter. Stitching,
  Boundary-Alignment und SurfaceExport geben bereits granulare interne Fehlerursachen aus.
- Das Quality-Modell in `CityGmlElements/Quality` ist versionsneutral und an die CityGML Quality ADE
  angelehnt, aber die vollständige Übernahme der ADE-Fehler- und Reparaturtaxonomie ist noch offen.
- Die SQLite-Logs enthalten inzwischen strukturierte Healing-Fehler, nutzen ihr Potenzial für
  detaillierte geometrische Diagnose aber noch nicht vollständig.

## Bewusst offene Folgearbeiten

Diese Punkte sind nicht Teil des abgeschlossenen Winding-Umbaus:

1. Den neuen Korrektheitsstand auf `DDn` als Release-Performance- und Fehlerprofil messen. Eine
   Performanceoptimierung darf die 19/19-TestKlein-Baseline nicht verändern.
2. Die hohe Anzahl von 26 Ausgabe-Solids in TestKlein ist topologisch zulässig und verifiziert, kann
   aber bei Bedarf fachlich gegen die erwarteten Gebäude-/Nebengebäude-Komponenten geprüft werden.
   Solids dürfen nicht allein zur Reduktion der Anzahl zwangsweise verbunden werden.
3. Eigene gezielte Tests für tatsächlich ausgeführtes planares HoleClosing und den Ear-Clipping-
   Fallback ergänzen. Im aktuellen TestKlein-Lauf waren beide Zähler null.
4. Surface-Attribute, die geometrieabhängig sind, bei Merge, Split und Export fachlich behandeln.
   Derzeit gilt weiterhin die bewusst vereinbarte deterministische Survivor-Regel.
5. Quality-Codes, RepairActions und persistierte Diagnosedetails weiter an die CityGML Quality ADE
   angleichen.
6. Erst nach stabilen DDn-Messungen weitere Allokationsoptimierungen in Winding-Klassifikation,
   Boundary-Alignment und SurfaceExport angehen. Korrektheit und Transaktionalität haben Vorrang.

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

`DDn` ist der Performancebenchmark, `TestKlein` der verpflichtende Korrektheitsbenchmark. Änderungen
werden zuerst mit TestKlein fachlich abgesichert und erst danach mit DDn hinsichtlich Laufzeit,
Allokationen und Fehlerprofil bewertet.

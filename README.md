# CityGmlHealer

CityGmlHealer liest CityGML-Dateien (LOD2-Gebäudemodelle, getestete Versionen 1.0, 2.0 und 3.0),
„heilt" fehlerhafte Gebäudegeometrien (Lücken, doppelte Punkte, degenerierte Polygone,
nicht-planare Flächen) zu **validen, geschlossenen Solids**, schreibt das Ergebnis in eine
SQLite-Datenbank (`BuildingParts.db` im Eingabeordner) und erzuegt eine geheilte Ausgabedatei "xxx_healed.gml". 
Geheilt wird immer ein ganzes `Building` mit allen seinen `BuildingParts` in einem Zug.

## Designziele

Das Projekt verfolgt ein einziges, nicht verhandelbares Ziel: Aus fehlerhaften, in der Praxis fast
immer leicht inkonsistenten CityGML-Eingabedaten wird ein **geometrisch valides Solid**. „Valide"
ist dabei kein Marketingbegriff, sondern über feste, geprüfte Bedingungen definiert:

1. **Water-tight (geschlossene Hülle).** Jede innere Kante des exportierten Solids hat exakt zwei
   anliegende Flächen. Offene Randkanten sind ein Loch und machen das Solid ungültig.
2. **Konsistente Orientierung.** Alle Flächennormalen zeigen konsistent nach außen.
3. **Planarität.** Jede als Polygon exportierte Fläche ist eben, innerhalb einer aus der
   gewählten Präzision abgeleiteten Rundungstoleranz. Nur echte Dreiecksflächen dürfen je Dreieck
   eine eigene Ebene haben.
4. **Zusammenhängende Flächen.** Eine Ausgabefläche besteht immer aus genau einer zusammenhängenden
   Komponente. Zerfällt eine ursprüngliche Fläche beim Heilen in mehrere getrennte Stücke, werden
   daraus mehrere eigenständige Ausgabeflächen — nie eine Fläche mit mehreren getrennten Teilen.
5. **Keine Überlappung.** Zerfällt ein Gebäudeteil in mehrere getrennte Solids (z. B. Haupthaus und
   Anbau), dürfen sich deren Volumen nicht überschneiden. Gemeinsame Grenzflächen sind erlaubt.

Weitere Leitplanken, die die Architektur prägen:

- **Originaldaten bleiben unangetastet.** Eingelesene Koordinaten werden nie gemittelt, projiziert
  oder stillschweigend durch einen Repräsentanten ersetzt. Jede Korrektur ist eine nachvollziehbare,
  zusätzliche Reparaturentscheidung mit eigenem Datensatz, nicht ein Überschreiben der Quelle.
- **Fehler sind Daten, keine Ausnahmen.** Jede Heilungsphase liefert einen strukturierten Grund
  (Phase, Ursache, betroffenes Geometrieziel, Parameter) statt einer Exception. Diese Gründe landen
  durchsuchbar in der SQLite-Ausgabe.
- **Ein fehlerhaftes Gebäude reißt nicht die ganze Datei mit.** Heilungseinheit ist das gesamte
  `Building` — es gelingt oder scheitert als Ganzes, passend zur Ausgabesemantik. Eine einzelne
  kaputte Geometrie oder Datei bricht nie den gesamten Lauf ab.
- **Kein Solid wird erzwungen.** Getrennte Gebäudeteile bleiben getrennte Solids, auch wenn das die
  Anzahl der Ausgabe-Solids erhöht. Optik oder Zählkomfort sind kein Grund, unabhängige Komponenten
  künstlich zu verbinden.
- **Performance ist der Datenmenge angemessen, aber niemals auf Kosten der Korrektheit.** Der Code
  ist bewusst allokationsarm und SIMD-nah geschrieben (reale Läufe verarbeiten je nach Datensatz
  zehntausende Gebäudeteile), Optimierungen werden aber immer zuerst gegen einen fachlichen
  Korrektheitsbenchmark abgesichert und erst danach an einem Performance-Benchmark bewertet.

## Architektur

Fünf Projekte, klar geschichtet (Abhängigkeiten von unten nach oben):

| Projekt | Aufgabe |
|---|---|
| `CityGmlGeometry` | Geometrische Grundbausteine (Ebenen, Vektor-Hilfsfunktionen, Präzisionsmodell) — keine Abhängigkeiten. |
| `CityGmlElements` | CityGML-Domänenmodell (`CityGmlFile → Building → BuildingPart → Surface → SurfaceGeometry → PosList`), XML-Import, Qualitätsmodell, SQLite-Export. |
| `CityGmlHealer` | Der eigentliche Heilungsalgorithmus: ein gemeinsames, indexbasiertes Dreiecksnetz **je Building**, darauf aufbauend Dedup/Plane-Fit, Winding-CDT, Stitching, Lochschluss, CoplanarUnion, Merge, Vereinfachung, Koordinatenreparatur, EmbeddedAppendageMerge, Export und abschließende Solid-Validierung. |
| `CityGmlHealerApp` | Das ausführbare CLI-Programm (siehe unten). |
| `Analyzer` | Manuelles Diagnosewerkzeug, nicht Teil des Produktionslaufs: heilt gezielt einzelne Buildings und gibt Zwischenschritte aus (siehe unten). |

Ausführliche Beschreibung des Heilungsverfahrens mit allen Phasen, Entscheidungen und Invarianten:
`doc/CityGmlHealer — Das Heilungsverfahren.html`. Chronologische Historie von Fixes und Messläufen:
`doc/DevelopmentLog.md`, `doc/PerformanceBaseline.md` (jeweils der neueste Eintrag ist maßgeblich).
Arbeitsbedingungen für KI-Agenten — Prüfläufe, Messmethodik, Code- und Dokumentationsregeln:
`AGENTS.md`.

## CityGmlHealerApp verwenden

### Bauen

```powershell
dotnet build CityGmlHealer.slnx -c Release -p:Platform=x64
```

Zielframework ist `net10.0` (`CityGmlGeometry`) bzw. `net10.0-windows` (übrige Projekte, wegen
`SQLitePCLRaw.bundle_winsqlite3`). Bis auf `Analyzer` (dort zusätzlich `AnyCPU`) deklariert jedes
Projekt x64 als einzige Plattform; `-p:Platform=x64` gehört deshalb an jeden `dotnet build`- und
`dotnet test`-Aufruf, sonst landet das Ergebnis in einem zweiten Ausgabeverzeichnis neben `bin/x64/`.

### Ausführen

```powershell
dotnet run --project CityGmlHealerApp -- "C:\gml-data" --decimals=3 --point-threshold=0.1 --plane-threshold=0.01 --functions=1000,1100
```

Ist ein Profil in `CityGmlHealerApp/Properties/launchSettings.json` vorhanden, werden automatisch die dort hinterlegten Startargumente verwendet. Um stattdessen die Startargumente hinter `--` zu nutzen muss zusätzlich `--no-launch-profile` hinzugefügt werden.

Alternativ die gebaute `CityGmlHealerApp.exe` im Folder `.\CityGmlHealerApp\bin\Debug` bzw. `Release`:

```powershell
.\CityGmlHealerApp.exe "C:\gml-data" --decimals=3 --point-threshold=0.1 --plane-threshold=0.01 --functions=1000,1100
```

Lesen, Heilen und Schreiben laufen als überlappende Pipeline: der streamende XML-Reader, mehrere
Heil-Threads und der SQLite-Schreiber arbeiten gleichzeitig. Die Ausgabe bleibt davon unberührt —
der Schreiber verarbeitet die Gebäude strikt in Eingabereihenfolge, Datenbank-Ids und Konsolenausgabe
sind deshalb identisch zu einem rein sequenziellen Lauf.

Das Ergebnis landet als `..._healded.gml` im angegebenen Eingabeordner. 
Außerdem wird das Zwischenergbnis in `BuildingParts.db` ebenfalls im Eingabeordner abgelegt. Eine vorhandene
Ergebnisdatenbank aus einem früheren Lauf wird dabei immer verworfen; die Datenbank entsteht erst
nach einem vollständig erfolgreichen Lauf durch atomares Umbenennen einer temporären Datei.

### Argumente

| Argument | Pflicht | Beschreibung |
|---|---|---|
| `<gml-folder-path>` | ja | Ordner mit `*.gml`-Dateien. Wird nicht rekursiv durchsucht. |
| `--decimals=<n>` | nein | Nachkommastellen des Rundungsrasters für Endkoordinaten (Default: `3`). |
| `--point-threshold=<n>` | nein | Toleranz für die globale Punkt-Deduplizierung (Default: `0.001`). |
| `--plane-threshold=<n>` | nein | Toleranz beim Ebenen-Fit (Default: `0.001`). |
| `--functions=<f1,f2,...>` | nein | Kommagetrennte CityGML-Gebäudefunktions-Codes als Filter (z. B. `1000,1100`). Fehlt das Argument, werden alle Gebäude ohne Kategorieprüfung eingelesen und repariert. |
| `--metrics[=<json-path>]` | nein | Schreibt Timing-, Allokations- und Workload-Metriken sowie eine Fehlerursachen-Aufschlüsselung als JSON. Ohne Pfad landet die Datei als `CityGmlHealer.metrics.json` im Eingabeordner. |
| `--verify` | nein | Prüft nach dem Lauf die Integrität der erzeugten SQLite-Datenbank (Fremdschlüssel, Validitätsketten) und gibt das Ergebnis auf der Konsole aus. |
| `--obj` | nein | Schreibt zusätzlich Wavefront-OBJ-Dateien in den Eingabeordner: `<GmlId>_source_<gml-datei>_<n>.obj` je Eingabe-`BuildingPart`, `<GmlId>_healed_<gml-datei>_<n>.obj` je erzeugtem Solid — in jeder Build-Konfiguration. **Standardmäßig aus**, da bei großen Batches spürbar langsamer, nur für die visuelle Kontrolle einzelner Läufe gedacht. Vorhandene `*.obj` im Eingabeordner werden zu Laufbeginn gelöscht. |
| `--max-parallelism=<n>` | nein | Anzahl der Heil-Threads (Default: Kernzahl − 2). Lesen und Schreiben laufen zusätzlich auf je einem eigenen Thread. `1` erzwingt den durchgehend sequenziellen Weg ohne jede Nebenläufigkeit — der Vergleichsmaßstab für Determinismusprüfungen. |
| `--gml2sqlite` | nein | erzeugt nur die geheilte Datenbank. Es findet kein Replacment der Geometrien in CityGML statt.|
| `--sqlite2gml` | nein | führt nur das Replacement in den Eingabedateien durch, basierend auf einer bereits vorhandenen `BuildingParts.db`. |
| `--replace-with-invalids` | nein | Ersetzt bei einer nicht erfolgreichen Heilung das invalide Gebäude mit dem CityGmlHealer-Ergebnis, anderen Falls wir das original invalide Gebäude beibehalten. | 
### Beispiel mit allen Optionen

```powershell
.\CityGmlHealerApp.exe "C:\gml-data" `
  --decimals=3 --point-threshold=0.05 --plane-threshold=0.02 `
  --functions=1000,1100,9998 `
  --max-parallelism=8 `
  --metrics --verify --obj
```

### Ausgabe

Für jede CityGml-Datei im Eingabeordner eine entsprechende `..._healded.gml` im gleichen Ordner.

`BuildingParts.db` enthält die vollständige Gebäudehierarchie
(`CityGmlFiles → Buildings → BuildingParts → Surfaces → SurfaceGeometries → PosLists`, dazu die
Lookup-Tabellen `SurfaceTypes` und `GeometryTypes`) sowie strukturierte Qualitätsinformationen
(`QualityIssues`, `RepairActions`, `Validations`) je Element.
Ein `Building` ist in der Datenbank nur dann als valide markiert, wenn **alle** seine
`BuildingParts` vollständig aus validen Solids bestehen. Scheitert die Heilung, wird das Gebäude
mit **allen** seinen Teilen als invalide geschrieben — die Quellgeometrie bleibt also erhalten und
bleibt auswertbar; nur unterhalb eines Teils, dessen Aufbau strukturell unbrauchbar ist, entfallen
Flächen, Geometrien und PosLists. Diese Validierung läuft in **jeder Build-Konfiguration** (auch im
Release-Build) — „valide" in der Datenbank bedeutet also immer tatsächlich geometrisch valide, nicht
nur bei einem manuellen Debug-Kontrolllauf.

Das Qualitätsmodell orientiert sich an der CityGML Quality ADE (Application Domain Extension) und
val3dity:

- **`QualityIssues`** enthalten neben dem internen, granularen Fehlergrund (Phase, Ursache,
  betroffenes Geometrieziel, Parameter) bei Bedarf zusätzlich einen standardisierten ADE-/
  val3dity-Fehlercode (z. B. `GE_S_NOT_CLOSED`, `GE_S_POLYGON_WRONG_ORIENTATION`,
  `GE_SO_BUILDINGPARTS_OVERLAP`) für maschinell auswertbare Diagnosen über Werkzeuggrenzen hinweg.
  Eine erkannte Volumenüberlappung wird dabei automatisch nach geometrischem Muster klassifiziert
  (z. B. `embedded-appendage` für einen fälschlich vom Erdgeschoss statt ab Dachhöhe modellierten
  Schornstein/Turmaufsatz).
- **`RepairActions`** dokumentieren, was bei einer erfolgreichen Heilung tatsächlich verändert
  wurde, auf der jeweils passenden Ebene: surface-identitätsrelevante Reparaturen (`RE_S_MERGED`,
  `RE_S_PLANE_RELAXED`, `RE_S_HOLE_FILLED`) je betroffener Ausgabefläche, Masseneffekte
  (`RE_B_POINTS_DEDUPLICATED`, `RE_B_EDGES_SIMPLIFIED`, `RE_B_COORDINATES_SNAPPED`) je Gebäude
  aggregiert, dazu `RE_BP_SURFACES_CHANGED` je BuildingPart und `RE_PL_CLOSURE_ADJUSTED` je PosList.
  Eine bereits saubere Eingabe erzeugt keine Einträge.
- **`Validations`** hält je erzeugter Datenbank genau eine Zeile mit den Lauf-Metadaten (Tool-Name
  und -Version, Build-Konfiguration, Zeitstempel, verwendete Toleranzen, Funktionsfilter,
  Eingabeordner) — ohne diese Angaben sind die gespeicherten Qualitätsergebnisse einer archivierten
  Datenbank später nicht mehr sinnvoll interpretierbar.

## Einzelfälle analysieren

Für die Fehlersuche an einem konkreten Gebäude gibt es das Projekt `Analyzer`. Es heilt die per
`gml:id` benannten Buildings aus EINER GML-Datei mit denselben Standardtoleranzen wie
`citygml2sqlite` und gibt die Zwischenschritte auf der Konsole aus:

```powershell
$env:GML_PATH = 'C:\gml-data\TestFehler.gml'
dotnet run --project Analyzer -c Debug -p:Platform=x64 -- BUILDING_ID1 BUILDING_ID2
```

Gesteuert wird es ausschließlich über Umgebungsvariablen: `GML_PATH` (Eingabedatei),
`DECIMALS`/`POINT_THRESHOLD`/`PLANE_THRESHOLD` (Toleranzen abweichend vom Produktions-Default),
`SURFACE_INFO`, `DEEP`, `PROBE_EDGE`, `STACK_TRACE`, `RING_DUMP`, `TRIANGLE_DUMP` (zunehmend
detaillierte Dumps). Details stehen in der Typ-Dokumentation von `Analyzer/Program.cs`. Das Werkzeug
ist bewusst kein Teil des Produktionslaufs und wird von `citygml2sqlite` nicht benutzt.

## Tests und Verifikation

```powershell
dotnet build CityGmlHealer.slnx -c Debug -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Debug -p:Platform=x64
dotnet build CityGmlHealer.slnx -c Release -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Release -p:Platform=x64
```

Das Testprojekt `CityGmlHealer.Tests` enthält MSTest-Regressionsprüfungen für Import, Heilung und
SQLite-Export (derzeit 60). Es läuft auf MSTest.Sdk/Microsoft.Testing.Platform: ein mitgegebenes
`--nologo` wird an die Testanwendung durchgereicht und führt dazu, dass **null** Tests laufen — also
immer die gemeldete Testanzahl ansehen, nicht nur den Exitcode. Zusätzlich existiert `tools/Test-CityGmlHealer.ps1` als reproduzierbarer
Korrektheitsbenchmark gegen einen festen Testdatensatz (`TestKlein`) mit erwarteter Erfolgsquote.

Weiterführende Details zur Pipeline-Reihenfolge und den internen Invarianten stehen in
`doc/CityGmlHealer — Das Heilungsverfahren.html`.

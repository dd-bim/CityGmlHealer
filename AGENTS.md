# AGENTS.md

Arbeitsanweisung für KI-Agenten (Claude Code, Codex und andere) in diesem Repository.

Diese Datei beschreibt **das Ziel und die Bedingungen**, nicht die Implementierung. Das Verfahren
selbst steht dort, wo es hingehört, und wird hier bewusst NICHT wiederholt:

| Frage | Dokument |
|---|---|
| Was tut das Programm, wie ruft man es auf, was steht in der Ausgabe? | `README.md` |
| Wie heilt die Pipeline im Einzelnen, welche Phase entscheidet was? | `doc/CityGmlHealer — Das Heilungsverfahren.html` |
| Was wurde wann warum geändert, welche Messwerte gab es? | `doc/DevelopmentLog.md`, `doc/PerformanceBaseline.md` |
| Warum ist eine konkrete Stelle so gebaut? | Die Typ-/Methodendoku direkt an der Stelle |

Es gab früher eine zentrale „aktueller Stand"-Datei (`CLAUDE.md`). Sie ist entfernt, weil sie
zwangsläufig gegen den Code driftete. **Lege keine neue an.** Neues Wissen gehört an die
Code-Stelle, ins README oder als datierter Eintrag ins DevelopmentLog.

## Das Ziel

Aus fehlerhaften, real fast immer leicht inkonsistenten CityGML-LOD2-Daten wird ein **geometrisch
valides Solid**. „Valide" ist über fünf harte Bedingungen definiert (water-tight, konsistente
Orientierung, Planarität, zusammenhängende Ausgabeflächen, keine Volumenüberlappung) — im Wortlaut
im README unter „Designziele". Nachgeprüft werden sie in `Export/SolidValidation` am tatsächlich
exportierten Ergebnis; Bedingung 4 erzwingt bereits `Export/SurfaceExport` selbst.

Fünf Leitplanken bestimmen jede Entwurfsentscheidung:

1. **Originaldaten bleiben unangetastet.** Koordinaten werden nie gemittelt, projiziert oder
   stillschweigend durch einen Repräsentanten ersetzt. Jede Korrektur ist ein eigener,
   nachvollziehbarer Datensatz.
2. **Fehler sind Daten, keine Ausnahmen.** Jede Phase liefert einen strukturierten Grund
   (`HealingFailureReason` + Phase + Geometrieziel + Parameter), keine Exception. `Try…(out …)`
   statt `throw` ist im Healing-Kern die Regel.
3. **Heilungseinheit ist das ganze `Building`.** Ein Gebäude gelingt oder scheitert als Ganzes, in
   EINEM `Healer.Heal`-Aufruf über ein gemeinsames `SolidMesh` aller seiner `BuildingParts`.
4. **Kein Solid wird erzwungen.** Passt ein Fall nicht sauber ins Muster, wird der Versuch sauber
   abgebrochen und der Defekt gemeldet — nie „irgendwie" zusammengebogen.
5. **Korrektheit vor Geschwindigkeit.** Optimierungen werden zuerst gegen den Korrektheits-
   benchmark abgesichert und erst danach an Laufzeit gemessen.

## Bedingungen für Agenten

### Vor jedem Commit

```powershell
dotnet build CityGmlHealer.slnx -c Debug   -p:Platform=x64
dotnet test  CityGmlHealer.slnx -c Debug   -p:Platform=x64 --no-build
dotnet build CityGmlHealer.slnx -c Release -p:Platform=x64
dotnet test  CityGmlHealer.slnx -c Release -p:Platform=x64 --no-build
git diff --check
```

Sollstand sind derzeit 60 grüne Tests je Konfiguration. **Immer die Testanzahl prüfen, nicht nur den
Exitcode** — und `dotnet test` niemals `--nologo` mitgeben: das Testprojekt läuft auf
MSTest.Sdk/Microsoft.Testing.Platform, das den Schalter durchreicht, und der Lauf endet dann mit
`gesamt: 0` und Exit 5, ohne dass ein fachlicher Fehler vorläge. Geprüft am 20. August 2026 in allen
vier Kombinationen: mit `--nologo` 0 Tests, ohne `--nologo` 60 Tests, jeweils unabhängig von
`-p:Platform=x64`.

`-p:Platform=x64` ist die Projektkonvention — alle Projekte außer `Analyzer` (dort `AnyCPU;x64`)
deklarieren x64 als einzige Plattform, und die vermessene Binärdatei liegt unter `bin/x64/Release/`.
Der Schalter gehört deshalb an jeden Aufruf; für die Testerkennung selbst ist er nicht nötig.

Beide Konfigurationen sind verbindlich, nicht nur Debug: der dokumentierte Produktionspfad ist
Release. Verhalten, das nur im Debug-Build existiert, ist ein Fehler, sofern es nicht ausdrücklich
Diagnose ist (`HealerDiagnostics`, Konsolenprotokoll je Gebäude).

### Verhaltensänderungen gegen echte Daten prüfen

Unit-Tests decken die Unit- und Smoke-Ebene ab, **nicht** das reale Fehlerprofil. Ein Umbau kann
grün durch alle 60 Tests gehen und trotzdem die Heilungsquote verschieben.

- **Korrektheitsbenchmark:** `tools/Test-CityGmlHealer.ps1 -TestDataPath <TestKlein-Ordner>`.
  Baseline: 7/14 Buildings, 7 Solids, Profil `orientation-conflict=1`,
  `solid-components-overlap=2`, `solid-surface-not-planar=4`.
- **Voller Datensatz:** `D:\Projekte\Starkregenzwilling\citygml` (13 GML, 593 MB, 9117 Buildings)
  mit `--decimals=3 --point-threshold=0.05 --plane-threshold=0.02 --functions=1000,1100,9998`.
  Sollergebnis: 7707 geheilt / 1410 gescheitert (15,47 %).
- **Vergleich immer semantisch**, nie per Byte-Diff der Datenbanken: die `Validations`-Zeile
  enthält einen Zeitstempel, deshalb weichen selbst zwei identische Läufe auf Byteebene ab.
  Verglichen werden Zeilenzahlen aller Tabellen, `IsValid` je Gebäude und je Part, das
  Fehlerhistogramm und die Ursachenliste je Gebäude.
- Liegt der Datensatz in der Umgebung des Agenten nicht vor (die TestKlein-/DDn-Daten liegen auf
  einem Laufwerk, das nicht immer gemountet ist): **das ausdrücklich sagen und den Nutzer bitten,
  den Lauf zu fahren.** Nie „verifiziert" behaupten, wenn nur die Unit-Tests liefen.

### Laufzeit messen

Die Entwicklungsmaschine ist thermisch gedeckelt; die CPU-Zeit für identische Arbeit steigt von
18,6 s (1 Thread) auf 54 s (16 Threads). Daraus folgt:

- Wall-Zeit-A/B zweier Fassungen ist **unbrauchbar**, sobald der Unterschied unter etwa 10 % liegt —
  es gewinnt systematisch, wer zuerst läuft. Wer es trotzdem misst, misst in **beiden Reihenfolgen**.
- Belastbar sind `--max-parallelism=1` (dort ist das Heilen der ganze Pfad) und die Phasenzeiten aus
  `--metrics`: ein Verhältnis innerhalb desselben Laufs und damit immun gegen thermische Drift.
- Für Feinprofile innerhalb einer Phase temporär eine per Umgebungsvariable aktivierte Zählerklasse
  einziehen und nach der Optimierung wieder entfernen — nicht raten.

### Determinismus

Lesen, Heilen und Schreiben laufen überlappend, aber die Ausgabe ist davon unberührt: der Schreiber
verarbeitet die Gebäude strikt in Eingabereihenfolge. Datenbank-Ids, OBJ-Nummerierung und
Konsolenausgabe müssen bitgleich zu `--max-parallelism=1` bleiben. Jede Änderung an der Pipeline
wird gegen diesen Maßstab geprüft.

### Code-Stil

- **Typsichere Ids** (`VertexId`, `HalfEdgeId`, `TriangleId`, `BlockId`, `PointIndex` in
  `Mesh/MeshIds.cs`) statt roher `int` in Signaturen.
- **Abgeleitete Toleranzen ausschließlich in `HealingTolerances`** — nie als lokale `private const`
  in einer Phase neu ausrechnen.
- **Rollback über `MeshBlockTransaction`/`TopologySnapshot`**, nicht handgebaut je Aufrufstelle.
- Allokationsarm und SIMD-nah: 3D-Punkte als `Vector256<double>`, 2D als `Vector128<double>` bzw.
  `Vector128<long>` für Rasterkoordinaten in der exakten Ganzzahlgeometrie, vorab dimensionierte
  Listen, `stackalloc`/`ArrayPool`/`Span`, Punkte relativ zum `Anchor`.
- Harte geometrische Entscheidungen exakt rechnen (`Int128`/Ganzzahl), nicht per
  Doppelpräzisions-Konsensheuristik. Diese Lehre stammt aus zwei realen Bugs (Y-Flip im
  Ohrabschneiden, Overflow im Kantenschnitt).
- Sprache: Bezeichner englisch, **Kommentare und Dokumentation deutsch**, Commit-Nachrichten
  englisch.

### Kommentare und Dokumentation

- Ein Kommentar erklärt, **was gilt und warum**, nicht was früher galt. Formulierungen wie „vorher",
  „bisher", „seit dem Umbau" gehören ins DevelopmentLog, nicht in den Code.
- Der Grund für eine nicht offensichtliche Entscheidung gehört an die Code-Stelle — gerade dann,
  wenn er eine naheliegende Alternative ausschließt.
- `doc/DevelopmentLog.md` und `doc/PerformanceBaseline.md` sind chronologisch und werden **nicht
  rückwirkend korrigiert**; der jeweils neueste Eintrag zu einem Thema gilt. Neue Erkenntnisse
  kommen als neuer, datierter Eintrag hinzu.

### Umfang und Commits

- Der Produktionspfad ist die Prozesskette in `citygml2sqlite/Program.cs`. Alles, was diese Kette
  nicht erreicht und kein benanntes Werkzeug ist, ist Ballast und gehört entfernt statt gepflegt.
- Mehrteilige Umbauten **Schicht für Schicht committen, solange die Änderung klein ist.** Der
  Versuch, einen fertigen großen Umbau nachträglich in bisectbare Commits zu zerlegen, ist in diesem
  Repo einmal gescheitert und kostet mehr, als er bringt (siehe DevelopmentLog, 20. August 2026).
- Änderungen an Verhalten, Messwerten oder Baselines gehören in denselben Commit wie die
  Aktualisierung der betroffenen Dokumente.

## Werkzeuge zur Fehlersuche

- `Analyzer` — heilt einzelne Buildings per `gml:id` und gibt Zwischenschritte aus; gesteuert über
  `GML_PATH`, `DECIMALS`/`POINT_THRESHOLD`/`PLANE_THRESHOLD`, `SURFACE_INFO`, `DEEP`, `PROBE_EDGE`,
  `STACK_TRACE`, `RING_DUMP`, `TRIANGLE_DUMP`. Aufruf siehe README.
- `--obj` schreibt Quell- und Ergebnisgeometrie als Wavefront-OBJ neben die GML-Eingabe.
- `--metrics[=<json>]` liefert Phasenzeiten, Allokationen, Workload und die Fehlerursachen-
  Aufschlüsselung; `--verify` prüft die erzeugte Datenbank read-only auf Fremdschlüssel und
  Validitätsketten.
- Punktuelle Diagnoseausgaben im Healing-Kern: `DIAG_PLANARITY=1`, `CR_DEBUG=1` (beide standardmäßig
  aus).
- `citygml2sqlite/Properties/launchSettings.json` ist versioniert und enthält die Debug-
  Startargumente mit lokalen Pfaden. Lokale Anpassungen daran nie ungefragt mitcommitten — und beim
  Aufräumen des Arbeitsbaums (`git checkout -- .`) daran denken, dass sie dabei verloren gehen.

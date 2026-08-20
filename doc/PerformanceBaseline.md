# Performance-Baseline

Chronologische Messchronik des Produktionspfads ab `citygml2sqlite/Program.cs`, einschließlich
GML-Import, Source-OBJ-Ausgabe, Healing und SQLite-Export. **Einträge werden nicht rückwirkend
korrigiert — der jeweils letzte Abschnitt beschreibt den aktuellen Stand**, die älteren bleiben als
Optimierungs-Chronik erhalten. Der erste Abschnitt stammt vom 15. Juli 2026.
Die optionale Messung wird mit `--metrics[=<json-path>]` aktiviert. `--verify` prüft anschließend
read-only die SQLite-Integrität und die Validitätsinvarianten; diese Prüfung liegt bewusst außerhalb
der aufgezeichneten Performancezeit.

## Reproduzierbarer Integrationstest

```powershell
.\tools\Test-CityGmlHealer.ps1 `
  -TestDataPath 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein'
```

Das Skript kopiert ausschließlich die GML-Datei in einen temporären Ordner. Datenbank und sonstige
Dateien im Originalordner bleiben unverändert. Festgeschriebene Erwartungen:

- 14 Buildings
- 19 Eingabe-BuildingParts
- 19 erfolgreich geheilte BuildingParts
- 0 fehlgeschlagene BuildingParts
- 26 Ausgabe-Solids
- genau ein Source-OBJ je Eingabe-BuildingPart
- SQLite `integrity_check=ok`
- keine Verletzung der Validitätskette Building -> BuildingPart -> Surface -> Polygon -> LinearRing
- alle MSTest-Regressionsprüfungen erfolgreich
- leeres Healing-Fehlerprofil; jeder neue fehlgeschlagene Pipelinepfad bricht den Test ab

Release-x64-Einzelmessung nach Wiederherstellung der Winding-Klassifikation:

| Kennzahl | Wert |
|---|---:|
| Laufzeit | 371,01 ms |
| CPU-Zeit | 375,00 ms |
| Peak Working Set | 48,62 MB |
| Allokationen | 24,31 MB |
| Gen0 / Gen1 / Gen2 | 3 / 1 / 0 |

Die kleine Datei dient primär der Korrektheitsregression, nicht als stabiler Mikrobenchmark.

## Optimierung 1: gebäudeweises Streaming

`ReadCityGml.BuildingReader` hält nur noch das jeweils aktuelle Building im Speicher. `Program.cs`
führt Import, Source-OBJ, Healing und SQLite-Export unmittelbar aus; die SQLite-Transaktion bleibt
trotzdem bis zum validierten Dateiende offen. Ein später XML-Fehler verwirft daher alle partiellen
Daten dieser GML-Datei. Erst danach wird ausschließlich der Dateifehler gespeichert.

Vergleich auf demselben DDn-Workload und mit demselben Release-Publish:

| Kennzahl | Ausgangsbasis | Streaming | Änderung |
|---|---:|---:|---:|
| Laufzeit | 109,54 s | 104,94 s | -4,2 % |
| CPU-Zeit | 106,59 s | 102,14 s | -4,2 % |
| Peak Working Set | 284.524.544 B | 144.879.616 B | -49,1 % |
| Allokationen | 55.587.769.840 B | 55.628.262.976 B | +0,1 % |
| Gen0 Collections | 6.719 | 6.642 | -1,1 % |
| Gen1 Collections | 674 | 2.077 | +208,2 % |
| Gen2 Collections | 112 | 52 | -53,6 % |

Die nahezu gleiche Gesamtallokation ist plausibel: Es entstehen weiterhin dieselben DTOs, sie
bleiben aber nicht mehr bis zum Ende einer großen GML-Datei erreichbar. Dadurch halbieren sich
Peak Working Set und Gen2-Collections. Die häufigeren Gen1-Collections sind der erwartete Tausch
gegen deutlich weniger langlebige Objekte. Sämtliche Workload- und Ergebniszähler sowie die
SQLite-Größe von 787.767.296 Bytes stimmen mit der Ausgangsbasis überein. `integrity_check` liefert
`ok`; alle sechs Validitätsinvarianten haben den Zähler null.

## Optimierung 2: SQLite-Bulkaufbau und direkte Koordinatenformatierung

Die sechs Sekundärindizes werden erst nach dem letzten Importdatensatz in einer Transaktion
aufgebaut. Während des Imports muss SQLite die B-Bäume daher nicht bei jedem Insert pflegen. Die
Arbeitsdatenbank verwendet ein Memory-Journal und `synchronous=OFF`; sie ist ohnehin eine
wegwerfbare `.tmp`-Datei und wird erst nach vollständig erfolgreichem Abschluss zum sichtbaren
Ergebnis umbenannt. Ein abgebrochener Lauf übernimmt niemals diese Datei.

Zusätzlich schreibt `Precision.TryFormatXYZ` jede Koordinate über einen Stack-Puffer direkt in die
`PosList`. Der vorher pro 3D-Punkt erzeugte temporäre XYZ-String entfällt.

| Kennzahl | Nur Streaming | SQLite optimiert | Änderung |
|---|---:|---:|---:|
| Laufzeit | 104,94 s | 102,09 s | -2,7 % |
| CPU-Zeit | 102,14 s | 102,73 s | +0,6 % |
| Peak Working Set | 144.879.616 B | 145.334.272 B | +0,3 % |
| Allokationen | 55.628.262.976 B | 54.725.242.816 B | -1,6 % |
| SQLite-Schreibzeit | 32,86 s | 27,60 s | -16,0 % |
| SQLite-Allokationen | 5,59 GiB | 5,04 GiB | -9,8 % |
| nachträglicher Indexaufbau | - | 0,84 s | - |

Gegenüber der ursprünglichen Ausgangsbasis beträgt die Laufzeitverbesserung insgesamt 6,8 %.
Alle Workload- und Tabellenzähler bleiben identisch. Die Datenbank ist mit 783.376.384 Bytes etwas
kleiner, weil die gesammelt aufgebauten Indizes kompakter gepackt sind. Alle sechs erwarteten
Sekundärindizes sind vorhanden, `integrity_check=ok`, `foreign_key_check` liefert keine Zeile und
alle Exportinvarianten bleiben erfüllt.

## Optimierung 3: allokationsarmer OBJ-Export

`BuildingPart.WriteObj` formatiert Double-Koordinaten und Vertexindizes über wiederverwendete
Stack-Puffer direkt in den `StreamWriter`. Im Batch-Pfad entfällt außerdem der 95.337-mal
wiederholte Verzeichnis-Check, weil `Program.cs` den vorhandenen GML-Ausgabeordner bereits vor dem
Lauf validiert. Andere Aufrufer behalten über den Defaultparameter weiterhin die sichere
Verzeichniserzeugung.

| Kennzahl | Vor OBJ-Optimierung | Finaler Stand | Änderung |
|---|---:|---:|---:|
| Source-OBJ-Zeit | 18,74 s | 17,24 s | -8,0 % |
| Source-OBJ-Allokationen | 2.775.998.848 B | 1.144.143.296 B | -58,8 % |
| Gesamtallokationen | 54.725.242.816 B | 53.409.454.592 B | -2,4 % |

Der abschließende DDn-Lauf benötigt 98,90 s bei 147.968.000 Bytes Peak Working Set. Gegenüber der
ursprünglichen Baseline sind das 9,7 % weniger Laufzeit, 48,0 % weniger Peak-Speicher und 3,9 %
weniger Gesamtallokationen. Alle Ergebniszähler, Integritätsprüfungen und Exportinvarianten bleiben
unverändert.

## Optimierung 4: direkter XmlReader-DTO-Parser

Der gebäudeweise Reader erzeugt keinen temporären LINQ-to-XML-Baum mehr. Building-, Part-,
Surface-, Polygon- und Ring-Daten werden direkt aus dem vorwärts laufenden `XmlReader` in die
flachen DTO-Arrays übertragen. Nicht akzeptierte Gebäudefunktionen überspringen ihre nachfolgende
Geometrie entsprechend der CityGML-Schema-Reihenfolge, bevor DTO-Listen entstehen.

| Kennzahl | XElement-Streaming | Direkter XmlReader | Änderung |
|---|---:|---:|---:|
| Reader-Zeit | 28,05 s | 15,50 s | -44,7 % |
| Reader-Allokationen | 22.973.768.824 B | 5.064.319.832 B | -78,0 % |
| Gesamtlaufzeit | 98,75 s | 84,05 s | -14,9 % |
| Gesamtallokationen | 51.648.966.568 B | 33.732.459.736 B | -34,7 % |
| Gen2 Collections | 57 | 26 | -54,4 % |

Gegenüber der ursprünglichen Baseline sinkt die Laufzeit damit um 23,3 %, der Peak Working Set um
49,2 % und die Gesamtallokation um 39,3 %. Zusätzlich zum regulären `TestKlein`-Lauf wurde ein
vollständig ausschließender Funktionsfilter geprüft; er erzeugt erwartungsgemäß keine Buildings,
BuildingParts oder OBJ-Dateien. DDn behält alle Zähler und die Datenbankgröße von 783.376.384 Bytes
bei; `--verify` ist erfolgreich.

## Korrektur 5: Punkt auf vorhandener CDT-Kante

`SolidMesh.InsertPoint` verwendet den von der rein lesenden Lokalisierung bereits ermittelten
Nullkanten-Treffer jetzt unmittelbar für `SplitEdgeAtVertex`. Ein Punkt im Inneren einer vorhandenen
Real/Real- oder Real/Ghost-Kante erzeugt dadurch keine degenerierte Bowyer-Watson-Kavität mehr. Die
gemeinsame Split-Mutation erzeugt zwei zusätzliche Dreiecke, verdrahtet alle gespiegelten
Halbkanten, erhält Fixed-Flags und Ghost-Ecke und stellt lokal die Delaunay-Bedingung wieder her.
Eine Kollision mit einem bereits vorhandenen Rastervertex wird weiterhin vor jeder Mutation
abgelehnt.

Deterministische Tests prüfen innere Kante, Hüllkante/Ghost-Fächer, CCW-Flächen, Twin-Symmetrie,
anschließende Constraint-Suche und den mutationsfreien Kollisionsabbruch. `TestKlein` bleibt mit
10 erfolgreichen und 9 fehlgeschlagenen BuildingParts unverändert. Auf DDn wird genau ein zuvor im
Surface-Ingest abgebrochenes BuildingPart zusätzlich vollständig geheilt:

| Ergebnis | Vor Edge-Split | Mit Edge-Split |
|---|---:|---:|
| erfolgreich geheilte BuildingParts | 74.473 | 74.474 |
| fehlgeschlagene BuildingParts | 20.864 | 20.863 |
| Ausgabe-Solids | 74.878 | 74.879 |

Alle übrigen Workload-Zähler bleiben gleich; `integrity_check`, `foreign_key_check` und sämtliche
Exportinvarianten sind weiterhin erfolgreich. Die Kontrollmessung erfolgte per normalem
Release-Build und ersetzt deshalb nicht die getrimmte ReadyToRun-Performancebaseline.

## Optimierung 6: wiederverwendeter CollinearCleanup-Workspace

`CollinearCleanup` baut den Fixed-Kantenindex einer Surface nur noch einmal pro Durchlauf auf und
verwendet ihn für alle ihre Boundary-Ringe. Kanten-Owner und Vertex-Inzidenzen sind kompakte
Werttypen in wiederverwendeten Dictionaries; die früheren Ownerarrays, `PhysicalEdge`-Objekte und
LINQ-`Distinct`/`OrderBy`-Pipelines entfallen. Kandidaten-, Removal-, Ring- und Dreiecks-Scratch wird
über sämtliche Vereinfachungsbatches eines BuildingParts wiederverwendet. Ringdaten werden direkt
in exakt dimensionierte Arrays geschrieben; Commit und Rollback benötigen keine `ToArray()`-
Snapshots mehr.

DDn-Vergleich im normalen x64-Release-Build:

| Kennzahl | Vorher | Optimiert | Änderung |
|---|---:|---:|---:|
| CollinearCleanup-Allokationen | 6,32 GiB | 2.875.753.912 B (2,68 GiB) | ca. -57,6 % |
| CollinearCleanup-Laufzeit | 4,52 s | 4,41 s | ca. -2,4 % |
| Gesamtallokationen des Laufs | 32.264,75 MiB | 28.334,83 MiB | -12,2 % |

Eine zusätzlich geprüfte rein sortierbasierte Variante reduzierte die Phasenallokation nur um
weitere 1,6 %, erhöhte die Phasenzeit aber auf 5,07 s; sie wurde deshalb nicht übernommen.
`TestKlein` entfernt weiterhin 21 Solidkanten-Vertices und behält alle Ergebniszähler. Ein
synthetischer geschlossener Solid prüft zusätzlich, dass ein gemeinsamer kollinearer Vertex aus
beiden angrenzenden Walls entfernt wird und das Netz danach geschlossen bleibt. DDn bleibt bei
74.474 erfolgreichen, 20.863 fehlgeschlagenen BuildingParts und 74.879 Ausgabe-Solids;
`integrity_check`, `foreign_key_check` und alle Exportinvarianten sind erfolgreich.

## Optimierung 7: allokationsarmer SQLite-Schreibkontext

Die vorbereiteten SQLite-Kommandos adressieren ihre Parameter über die feste Ordinalposition statt
über eine wiederholte Namenssuche. Hierarchie-Inserts lesen die neue ID nach `ExecuteNonQuery`
direkt über `sqlite3_last_insert_rowid`, sodass die zusätzliche `RETURNING`-Resultset-Verarbeitung
entfällt. Attribute und Quality-Parameter werden mit einem wiederverwendeten
`ArrayBufferWriter<byte>` und `Utf8JsonWriter` serialisiert; temporäre Parameter-Dictionaries und
wiederholte Enum-Formatierungen entstehen nicht mehr. Doppelte Quality-Parameternamen behalten
wie zuvor den letzten Wert.

DDn-Vergleich im normalen x64-Release-Build:

| Kennzahl | Vorher | Optimiert | Änderung |
|---|---:|---:|---:|
| SQLite-Schreibzeit | 26,48 s | 17,75 s | -33,0 % |
| SQLite-Allokationen | ca. 5,04 GiB | 4.797.828.768 B (4,47 GiB) | ca. -11,3 % |
| Gesamtallokationen des Laufs | 28.334,83 MiB | 27.740,18 MiB | -2,1 % |

Ein Persistenztest deckt Hierarchie-IDs trotz dazwischenliegender Quality-Inserts, JSON-Escaping,
Enumwerte, Zielindizes, gelöste Fehlercodes und die Semantik doppelter Parameter ab. `TestKlein`
und DDn bestehen `--verify`; DDn bleibt bei 74.474 erfolgreichen und 20.863 fehlgeschlagenen
BuildingParts sowie 74.879 Ausgabe-Solids.

## Optimierung 8: kompakter CoordinateRepair-Workspace

Die Vertex-zu-Surface-Inzidenz ist nun eine dichte CSR-Struktur aus Offset- und Blockindex-Array
statt eines Dictionaries mit einer separaten Liste je Vertex. Ein einziges wiederverwendetes
BitSet dedupliziert die Vertices je Surface. Ebenengleichungen liegen für normale Gebäudeecken auf
dem Stack und verwenden nur bei ungewöhnlich hoher Inzidenz den `ArrayPool`. Auch die gerundeten
Rasterkandidaten werden über eine kleine offene Hashtabelle auf dem Stack dedupliziert. Relaxations-
kandidaten und Flächeninhalte nutzen indexbasierte BitSets beziehungsweise Arrays; LINQ-Sortierungen,
per-Vertex-Listen und HashSets entfallen. Die finalen Vertexkoordinaten liegen ebenfalls in einem
dichten Array mit Belegungs-BitSet statt in einem Dictionary, da virtuelle Vertex-IDs lückenlos sind.

DDn-Vergleich im normalen x64-Release-Build:

| Kennzahl | Vorher | Optimiert | Änderung |
|---|---:|---:|---:|
| CoordinateRepair-Laufzeit | 6,75 s | 4,18 s | -38,1 % |
| CoordinateRepair-Allokationen | 3,66 GiB | 121.570.688 B (0,11 GiB) | ca. -96,9 % |
| Gesamtallokationen des Laufs | 27.740,18 MiB | 24.122,40 MiB | -13,0 % |

Eine End-to-End-Regression führt denselben Solid zweimal durch den Healer und prüft identische,
bereits auf dem Dezimalraster liegende Endkoordinaten. `TestKlein` und DDn bestehen weiterhin
`--verify`; DDn bleibt bei 74.474 erfolgreichen und 20.863 fehlgeschlagenen BuildingParts sowie
74.879 Ausgabe-Solids.

## DDn-Release-Baseline

Konfiguration:

- getrimmter, selbstenthaltener Release-Publish mit ReadyToRun
- .NET 10.0.10, Windows x64
- 16 logische Prozessoren, Workstation GC
- `decimals=3`
- `point-threshold=0.05`
- `plane-threshold=0.02`
- Functions `1000,1100,9998`

Workload:

| Kennzahl | Wert |
|---|---:|
| GML-Dateien | 99 |
| Eingabegröße | 4.491.928.843 Bytes |
| Buildings | 82.937 |
| Eingabe-BuildingParts | 95.337 |
| Surfaces | 1.144.438 |
| Punkte | 6.385.647 |
| erfolgreich geheilte BuildingParts | 74.473 |
| fehlgeschlagene BuildingParts | 20.864 |
| Ausgabe-Solids | 74.878 |
| Source-OBJ-Dateien | 95.337 |
| Source-OBJ-Größe | 0,251 GiB |
| SQLite-Größe | 787.767.296 Bytes |

Gesamtmessung:

| Kennzahl | Wert |
|---|---:|
| Laufzeit | 109,54 s |
| CPU-Zeit | 106,59 s |
| Peak Working Set | 284,52 MB |
| Allokationen | 55.587.769.840 Bytes |
| Gen0 / Gen1 / Gen2 | 6.719 / 674 / 112 |

Äußere Phasen:

| Phase | Laufzeit | Allokationen |
|---|---:|---:|
| ReadCityGml | 38,44 s | 23,04 GiB |
| SqliteWrite | 32,89 s | 5,58 GiB |
| Healing | 20,72 s | 20,37 GiB |
| SourceObjExport | 17,05 s | 2,58 GiB |
| DatabaseSetup | 0,03 s | < 0,01 GiB |

Healer-Phasen:

| Phase | Laufzeit | Allokationen |
|---|---:|---:|
| CoordinateRepair | 6,75 s | 3,66 GiB |
| CollinearCleanup | 4,55 s | 6,32 GiB |
| SurfaceIngest | 4,11 s | 3,78 GiB |
| InitialGeometry | 2,49 s | 2,34 GiB |
| SurfaceExport | 1,05 s | 2,18 GiB |
| StitchingAndBoundaryAlignment | 0,97 s | 1,19 GiB |
| SurfaceMerge | 0,56 s | 0,47 GiB |
| HoleClosing | 0,01 s | < 0,01 GiB |

Die separat ausgeführte Prüfung der 0,734-GiB-Datenbank dauerte 2,51 Sekunden. Ergebnis:
`integrity_check=ok` und jeweils null Verstöße gegen alle sechs Exportinvarianten.

## Interpretation

Die aktuelle Laufzeit ist bereits gut, der GC-Druck ist aber hoch: Die kumulierten Allokationen
entsprechen mehr als dem Zwölffachen der GML-Eingabegröße. Die Messung bestätigt als erste
Optimierungsziele:

1. GML-Reader gebäudeweise streamen und dessen temporäre XML-/DTO-Allokationen reduzieren.
2. Healer-Workspace über BuildingParts hinweg wiederverwenden.
3. Allokationen in `CollinearCleanup`, `CoordinateRepair`, `SurfaceIngest` und `SurfaceExport`
   gezielt reduzieren.
4. PosList- und OBJ-Formatierung ohne temporäre Zeichenkette je Punkt implementieren.

Jeder weitere Performance-Umbau wird zuerst mit `TestKlein` validiert und anschließend mit denselben
DDn-Parametern gegen diese Baseline verglichen.

## Meilenstein-Snapshot 21. Juli 2026 (nach Building-weiter Heilung + Appendage)

Die historischen Tabellen oben (Stand 15. Juli 2026 und früher) beschreiben den Pfad **vor**
Building-weiter Heilung, SolidValidation-im-Release und den späteren Phasen. Sie bleiben als
Optimierungs-Chronik erhalten. Eine formelle 1:1-Neuvermessung aller Tabellen steht noch aus.

**DDn Release-x64** (`decimals=3`, `point=0.05`, `plane=0.02`, `functions=1000,1100,9998`, ohne `--obj`,
99 GML, ~4,18 GB Eingabe, 82.937 Buildings), Metrikdatei `metrics_DDn_newell_20260721_134323.json`:

| Kennzahl | Wert |
|---|---:|
| Laufzeit (gesamt) | ~90 s (typisch 83–90 s je Lauf) |
| Healing-Phase | ~49 s |
| Geheilt / Fehlgeschlagen | 73.376 / 9.561 |
| Erfolgsquote Buildings | 88,47 % |
| SurfaceExport-Fehler | 0 |
| Peak Working Set (Beispiel) | ~102 MB |
| Allokationen (Beispiel) | ~44 GiB |

Healing-Phasen (Beispiel desselben Laufs, absteigend): CoordinateRepair, SurfaceMerge, CollinearCleanup,
SurfaceIngest, InitialGeometry, SurfaceExport, Stitching, EmbeddedAppendageMerge (~0,4–0,5 s).

**TestKlein** (gleiche Toleranzen/Funktionen): 7/14 Buildings, 7 Solids; siehe `tools/Test-CityGmlHealer.ps1`.

## Stand 20. August 2026 — überlappende Pipeline und CoordinateRepair-Schnellweg

Gemessen auf dem Dresdner LOD2-Datensatz (`D:\Projekte\Starkregenzwilling\citygml`, 13 GML-Dateien,
593 MB, 9117 Buildings), Release x64, `decimals=3 point=0.05 plane=0.02 functions=1000,1100,9998`.
Ergebnis in allen Messungen unverändert: 7707 geheilt / 1410 fehlgeschlagen (15,47 %).

| Fassung | Wall-Zeit |
|---|---:|
| rein sequenziell (`--max-parallelism=1`) | 16,6 s |
| Stapel-Parallelisierung (Commit `3053185`) | 11,6 s |
| überlappende Pipeline (Commit `20e6db3`) | 9,4 s |

Lesen, Heilen und Schreiben laufen seither gleichzeitig. Vorgabe sind `Kernzahl − 2` Heil-Threads,
weil Lesen und Schreiben je einen eigenen Thread belegen und den kritischen Pfad bilden.

`CoordinateRepair` (Commit `1438bc0`): stabile Vertices überspringen die vollständige
Kandidatensuche. Phasenzeit 3755 ms → 1879 ms, Heilen insgesamt −16,1 % (sequenziell gemessen).

**Messmethodik auf dieser Maschine:** die CPU-Zeit für identische Arbeit steigt von 18,6 s (1 Thread)
auf 54 s (16 Threads) — eine leistungsbegrenzte mobile CPU, bei der mit jedem Thread jede Stufe
langsamer wird. Wall-Zeit-A/B zweier Fassungen ist deshalb unbrauchbar, sobald der Unterschied unter
etwa 10 % liegt; in einem A/B-Lauf gewinnt systematisch, wer zuerst läuft. Belastbar sind nur
`--max-parallelism=1` und die Phasenzeiten aus `--metrics`, die als Verhältnis innerhalb desselben
Laufs gegen thermische Drift immun sind.

**Korrektheitsprüfung jeder dieser Änderungen:** Zeilenzahlen aller sieben Tabellen, `IsValid` je
Gebäude und je Part, Fehlerhistogramm und Ursachenliste je Gebäude gegen den vorherigen Stand
verglichen — durchgehend identisch. Für `CoordinateRepair` zusätzlich alle 155.025 exportierten
PosLists Wert für Wert: bitgleich. Ein Byte-Vergleich der Datenbanken ist untauglich, da die
Lauf-Metadaten einen Zeitstempel enthalten.

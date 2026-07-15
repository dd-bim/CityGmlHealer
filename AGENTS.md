# AGENTS.md

This file provides guidance to Codex (Codex.ai/code) when working with code in this repository.

## Projektüberblick

CityGmlHealer liest CityGML-1.0-Dateien (LOD2-Gebäudemodelle), „heilt" fehlerhafte BuildingPart-Geometrien (Lücken, doppelte Punkte, degenerierte Polygone, nicht-planare Flächen) zu geschlossenen Solids und schreibt die Ergebnisse in eine SQLite-Datenbank (`BuildingParts.db` im Eingabeordner).

## Befehle

```powershell
# Build (Solution im neuen .slnx-Format, Plattform ist immer x64)
dotnet build CityGmlHealer.slnx

# Automatisierte Parser- und SQLite-Transaktionstests
dotnet test CityGmlHealer.slnx -p:Platform=x64

# Ausführen (CLI-Einstiegspunkt)
dotnet run --project citygml2sqlite -- "C:\gml-data" --decimals=3 --point-threshold=0.1 --plane-threshold=0.01 --functions=1000,1100

# Reproduzierbarer TestKlein-Integrationslauf auf einer temporaeren Kopie
.\tools\Test-CityGmlHealer.ps1 -TestDataPath "E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein"
```

- Argumente: Ordner mit `*.gml`-Dateien (Pflicht), `--decimals`, `--point-threshold`, `--plane-threshold`, `--functions` (Filter auf CityGML-Gebäudefunktions-Codes, z. B. 1000 = Wohngebäude).
- `CityGmlHealer.Tests` enthält synthetische Parser- und SQLite-Transaktionstests. Die Fixtures
  werden zur Laufzeit in temporären Verzeichnissen erzeugt; reale GML-Testdaten sind dafür nicht erforderlich.
- Zielframework ist **net10.0** (CityGmlGeometry) bzw. **net10.0-windows** (übrige Projekte, wegen `SQLitePCLRaw.bundle_winsqlite3`). Nur x64.
- Reale Startargumente für das Debugging stehen in `citygml2sqlite/Properties/launchSettings.json` (verweist auf lokale Testdaten unter `E:\Arbeit\...`).
- `--metrics[=<json-path>]` schreibt Laufzeit-, Allokations-, Workload- und Healer-Phasenmessungen;
  `--verify` prüft danach SQLite-Integrität und Exportinvarianten. Die aktuelle Release-Baseline für
  `TestKlein` und `DDn` steht in `doc/PerformanceBaseline.md`.

## Architektur

Vier Produktionsprojekte mit klarer Schichtung (Abhängigkeiten von unten nach oben) sowie das
separate Testprojekt `CityGmlHealer.Tests`:

1. **CityGmlGeometry** — geometrische Grundbausteine, keine Abhängigkeiten.
   - `Precision`: zentrales Toleranz-/Rundungsobjekt (decimals, point-/plane-threshold), wird durch die gesamte Pipeline gereicht.
   - `Planes/`: einheitlicher `Plane`-Werttyp, `PlaneFit` und `PlaneKind` für horizontale, vertikale und allgemeine Ebenen.
   - `BitSet`, `VectorExtensions` (u. a. `TryGetRoundedIntersection` für die direkte Integer-Gitter-Rundung bei Kantenschnitten, siehe Punkt 3) als Hilfsstrukturen.
   - Nutzt `unsafe` und hat Overflow-Checks (`CheckForOverflowUnderflow`) in Debug **und** Release aktiviert.

2. **CityGmlElements** — CityGML-Domänenmodell und I/O.
   - `Elements/`: `CityGmlFile` → `Building` → `BuildingPart` → `Surface` → `Polygon` → `LinearRing`; `SurfaceType` (Ground/Roof/Wall).
   - `ReadCityGml`: gebäudeweises, DOM-freies XML-Streaming direkt in DTOs; filtert Gebäude nach Funktionscodes.
   - `Quality/`: versionsneutrales, an die CityGML Quality ADE angelehntes Modell aus `QualityResult`, lokalisierten `QualityIssue`s und getrennten `RepairAction`s.
   - `WriteSqlite`: SQLite-Persistenz (Microsoft.Data.Sqlite mit winsqlite3).

3. **CityGmlHealer** — der eigentliche Heilungsalgorithmus.
   - `Healer.Heal(...)`: globale Pipeline aus Dedup/Plane-Fit, Surface-Ingest, transaktionalem Stitching, kollinearer Randangleichung, Lochschluss, Surface-Merge, solid-weiter Kantenvereinfachung, Koordinaturreparatur und Export. Das Ergebnis enthält Status, fehlgeschlagene Phase, lokalisierte QualityIssues und die Ausgabe-Solids; `TryHeal` bleibt als bool-Kompatibilitätsadapter. Die Kantenvereinfachung entfernt einen Vertex stets gemeinsam aus allen angrenzenden Surfaces und trianguliert diese vor dem Commit vollständig neu. CoordinateRepair löst jeden Vertex auf dem `decimals`-Raster gegen alle verbindlichen Ebenen; nicht gemeinsam erfüllbare Surface-Zwänge werden priorisiert gelockert und bei Bedarf als Dreieckspolygone derselben semantischen Surface exportiert.
   - `Mesh/SolidMesh*`: ein gemeinsames, indexbasiertes Dreiecksnetz für das gesamte BuildingPart. Alle Flächen verwenden globale Punktindizes; constrained Delaunay-Operationen arbeiten auf flachen `int`-Arrays mit Ghost-Dreiecken und Integer-Raster.
   - `Healing/`: getrennte Pipelinephasen; `Export/SurfaceExport` erzeugt je Solid-Komponente ein Ausgabe-BuildingPart. Der SQLite-Export rundet absolute Koordinaten auf `Precision.Decimals`; der beim Import erzeugte Anchor liegt deshalb selbst auf diesem Raster.

4. **citygml2sqlite** — CLI (`Program.cs`): Argument-Parsing, Datei-Schleife, Fortschrittsausgabe, Erfolgs-/Fehlerstatistik.
   - Ein Building wird nur als gültig persistiert, wenn alle seine BuildingParts erfolgreich zu validen Solids geheilt wurden. Gültige Buildings enthalten nur geheilte Solids; ungültige Buildings enthalten ausschließlich die rekursiv invalid markierten Fehlerpfade, gültige Geschwister entfallen.
   - Vor jedem Lauf werden `BuildingParts.db`, deren temporäre Datei und alle `*.obj` im GML-Ordner gelöscht. Für jedes Eingabe-BuildingPart wird dort ein Source-OBJ erzeugt; Debug ergänzt geheilte OBJ-Varianten und ausführliche Konsolendiagnostik.

## Performance-Stil

Der Code ist bewusst auf Performance getrimmt — beim Bearbeiten diesen Stil beibehalten:
- 3D-Punkte sind `Vector256<double>` (x, y, z, w=0), 2D-Punkte `Vector128<double>`; SIMD-Intrinsics statt eigener Vektorklassen. Punkte werden relativ zu einem `Anchor` (Bounding-Box-Mitte) gespeichert.
- Vorab dimensionierte Listen/Arrays, wiederverwendete Cache-Collections als Felder (`_cavityQueue` usw.), `stackalloc`, `ArrayPool`, `Span`/`ReadOnlySpan` in Signaturen.
- Fehlerbehandlung über `bool Try...(..., out ...)`-Muster plus Fehler-Flags, nicht über Exceptions.

## Debug-Ausgaben

- Im DEBUG-Build löscht `Program.Main` beim Start alle `*.obj`/`*.svg` neben der EXE.
- `SolidMesh.WriteObj(...)` und `BuildingPart.WriteObj(...)` schreiben Wavefront-OBJ-Dateien. Im DEBUG-Build sammelt `HealerDiagnostics` Batch-Zähler, die `Program.Main` am Ende ausgibt.

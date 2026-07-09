# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Projektüberblick

CityGmlHealer liest CityGML-1.0-Dateien (LOD2-Gebäudemodelle), „heilt" fehlerhafte BuildingPart-Geometrien (Lücken, doppelte Punkte, degenerierte Polygone, nicht-planare Flächen) zu geschlossenen Solids und schreibt die Ergebnisse in eine SQLite-Datenbank (`BuildingParts.db` im Eingabeordner).

## Befehle

```powershell
# Build (Solution im neuen .slnx-Format, Plattform ist immer x64)
dotnet build CityGmlHealer.slnx

# Ausführen (CLI-Einstiegspunkt)
dotnet run --project citygml2sqlite -- "C:\gml-data" --decimals=3 --point-threshold=0.1 --plane-threshold=0.01 --functions=1000,1100
```

- Argumente: Ordner mit `*.gml`-Dateien (Pflicht), `--decimals`, `--point-threshold`, `--plane-threshold`, `--functions` (Filter auf CityGML-Gebäudefunktions-Codes, z. B. 1000 = Wohngebäude).
- Es gibt **keine Testprojekte** in der Solution.
- Zielframework ist **net10.0** (CityGmlGeometry) bzw. **net10.0-windows** (übrige Projekte, wegen `SQLitePCLRaw.bundle_winsqlite3`). Nur x64.
- Reale Startargumente für das Debugging stehen in `citygml2sqlite/Properties/launchSettings.json` (verweist auf lokale Testdaten unter `E:\Arbeit\...`).

## Architektur

Vier Projekte mit klarer Schichtung (Abhängigkeiten von unten nach oben):

1. **CityGmlGeometry** — geometrische Grundbausteine, keine Abhängigkeiten.
   - `Precision`: zentrales Toleranz-/Rundungsobjekt (decimals, point-/plane-threshold), wird durch die gesamte Pipeline gereicht.
   - `Plane/`: `IPlane` mit den Implementierungen `GeneralPlane`, `HorizontalPlane`, `VerticalPlane` (Ebenen-Fitting je Flächenart).
   - `BitSet`, `VectorExtensions` (u. a. `TryGetRoundedIntersection` für die direkte Integer-Gitter-Rundung bei Kantenschnitten, siehe Punkt 3) als Hilfsstrukturen.
   - Nutzt `unsafe` und hat Overflow-Checks (`CheckForOverflowUnderflow`) in Debug **und** Release aktiviert.

2. **CityGmlElements** — CityGML-Domänenmodell und I/O.
   - `Elements/`: `CityGmlFile` → `Building` → `BuildingPart` → `Surface` → `Polygon` → `LinearRing`; `SurfaceType` (Ground/Roof/Wall).
   - `ReadCityGml`: XML-Parsing (LINQ to XML, CityGML-1.0-Namespaces), filtert Gebäude nach Funktionscodes.
   - `Errors/`: Flag-Enums pro Ebene (`BuildingPartError`, `SurfaceError`, `PolygonError`, `LinearRingError`) — Fehler werden nicht geworfen, sondern als Flags am Objekt gesammelt.
   - `Corrections/`: analoge Flag-Enums, die dokumentieren, welche Korrekturen beim Heilen angewendet wurden.
   - `WriteSqlite`: SQLite-Persistenz (Microsoft.Data.Sqlite mit winsqlite3).

3. **CityGMLBuildingPartHealer** — der eigentliche Heilungsalgorithmus.
   - `BuildingPartSolid` (partial class über `BuildingPartSolid.cs`, `.Surface.cs`, `.Export.cs`): statische Pipeline `TryHeal(...)` — baut aus einem `BuildingPart` ein Solid, klassifiziert/fittet Ebenen pro Fläche, projiziert in 2D, repariert die Topologie und liefert bei Erfolg ein neues, geheiltes `BuildingPart` über den `out`-Parameter zurück (bei Misserfolg das Original). Geheilte/neue Surfaces enthalten die volle Geometrie; unverändert übernommene alte Surfaces werden komplett durchgereicht, veränderte/entfernte nur mit `SurfaceError` und leeren Daten. Die SQLite-Persistenz übernimmt ausschließlich `WriteSqlite` in CityGmlElements (Aufruf in `Program.cs`).
   - `Topology2D/Indexed/`: 2D-Topologie-Kern als index-basierte constrained Delaunay-Triangulation. `Triangulation` (partial class: `.Grid`, `.Insert`, `.Constrain`, `.Faces`) arbeitet auf flachen `int`-Arrays mit Ghost-Dreiecken für den unbeschränkten Rand; Koordinaten werden auf ein Integer-Raster skaliert (`TryDetermineGridScale`, `Vector128<long>`), echte Kantenschnitte per Snap-Rounding (`VectorExtensions.TryGetRoundedIntersection`: direkte Gitter-Rundung auf Int128-Basis, kein rationale Zwischendarstellung mehr nötig, als echter Vertex eingefügt) gelöst. `SurfaceCheck` ist das Bindeglied pro Fläche: `TryCreatePolygonPatch` (Contour-Rekonstruktion, Winding Numbers), `GetTriangles` (Export-Vermaschung), `TryMergePolygonEdges` (koplanarer Union-Merge mit strengerer Eindeutigkeitsprüfung). Die frühere DCEL-`Partition` (SubVertex/SubHalfEdge/exakte rationale Positionen auf Kanten) wurde vollständig durch die Index-Triangulation ersetzt.

4. **citygml2sqlite** — CLI (`Program.cs`): Argument-Parsing, Datei-Schleife, Fortschrittsausgabe, Erfolgs-/Fehlerstatistik.

## Performance-Stil

Der Code ist bewusst auf Performance getrimmt — beim Bearbeiten diesen Stil beibehalten:
- 3D-Punkte sind `Vector256<double>` (x, y, z, w=0), 2D-Punkte `Vector128<double>`; SIMD-Intrinsics statt eigener Vektorklassen. Punkte werden relativ zu einem `Anchor` (Bounding-Box-Mitte) gespeichert.
- Vorab dimensionierte Listen/Arrays, wiederverwendete Cache-Collections als Felder (`_cavityQueue` usw.), `stackalloc`, `ArrayPool`, `Span`/`ReadOnlySpan` in Signaturen.
- Fehlerbehandlung über `bool Try...(..., out ...)`-Muster plus Fehler-Flags, nicht über Exceptions.

## Debug-Ausgaben

- Im DEBUG-Build löscht `Program.Main` beim Start alle `*.obj`/`*.svg` neben der EXE.
- `BuildingPartSolid.WriteObj(...)` schreibt Wavefront-OBJ-Dateien. Manche Aufrufe sind über `#if false` / auskommentierte Zeilen deaktiviert und dienen als gezielt aktivierbare Debug-Hilfen bei Geometrieproblemen. Im DEBUG-Build sammeln mehrere `Diagnostics`-Klassen (`SurfaceCheck.FastPathDiagnostics` usw.) Batch-Zähler, die `Program.Main` am Ende ausgibt.

# AGENTS.md

This file provides guidance to Codex (Codex.ai/code) when working with code in this repository.
The authoritative current pipeline, invariants and open issues live in `CLAUDE.md`;
detailed fix history in `doc/DevelopmentLog.md`.

## Projektüberblick

CityGmlHealer liest CityGML-Dateien (LOD2-Gebäudemodelle, getestete Versionen 1.0, 2.0 und 3.0),
„heilt“ fehlerhafte Gebäudegeometrien zu **validen, geschlossenen Solids** und schreibt die Ergebnisse
in eine SQLite-Datenbank (`BuildingParts.db` im Eingabeordner). Die Heilung läuft **Building-weit**:
ein `SolidMesh` für alle `BuildingPart`s eines Gebäudes gemeinsam.

## Befehle

```powershell
# Build (Solution im neuen .slnx-Format, Plattform ist immer x64)
dotnet build CityGmlHealer.slnx -p:Platform=x64

# Automatisierte Parser-, Healer- und SQLite-Transaktionstests
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Debug -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Release -p:Platform=x64

# Ausführen (CLI-Einstiegspunkt)
dotnet run --project citygml2sqlite -- "C:\gml-data" --decimals=3 --point-threshold=0.05 --plane-threshold=0.02 --functions=1000,1100,9998

# Reproduzierbarer TestKlein-Integrationslauf auf einer temporären Kopie
.\tools\Test-CityGmlHealer.ps1 -TestDataPath "E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein"
```

- Argumente: Ordner mit `*.gml`-Dateien (Pflicht), `--decimals`, `--point-threshold`, `--plane-threshold`,
  `--functions` (optional; weggelassen = kein Filter), `--verify`, `--metrics[=<json>]`, `--obj` (Default aus).
- Zielframework **net10.0** / **net10.0-windows**, nur x64.
- Debug-Startargumente: `citygml2sqlite/Properties/launchSettings.json` (lokale Pfade unter `E:\Arbeit\...`).
- Performance-Historie: `doc/PerformanceBaseline.md`. Meilenstein-DDn-Snapshot (21. Juli 2026) dort und in `CLAUDE.md`.

## Architektur (kurz)

1. **CityGmlGeometry** — `Precision`, `Planes/`, `BitSet`, `VectorExtensions` (u. a. Newell-Fläche, Int128-Schnitte).
2. **CityGmlElements** — DTO-Modell, `ReadCityGml`, Quality ADE, `WriteSqlite`.
3. **CityGmlHealer** — Pipeline in `Healer.Heal(Building)`:
   `InitialGeometry` → `SurfaceIngest` → `StitchingAndBoundaryAlignment` (+ `CoplanarUnion`) →
   `HoleClosing` → `Restitching` → `SurfaceMerge` → `CollinearCleanup` → `CoordinateRepair`
   (inkl. struktureller H/V-Ausgleichung, `BlockPlaneRefit`/`WallGroundLinking`) →
   **`EmbeddedAppendageMerge`** → `SurfaceExport` → `SolidValidation`.
4. **citygml2sqlite** — CLI, Batch, Metriken, Persistenz.

## Performance-Stil

- 3D-Punkte `Vector256<double>`, 2D `Vector128<double>`; SIMD; Punkte relativ zu `Anchor`.
- Vorab dimensionierte Listen, `stackalloc`/`ArrayPool`/`Span`; `Try...`-Muster statt Exceptions.

## Debug-Ausgaben

- DEBUG: `Program.Main` löscht `*.obj`/`*.svg` neben der EXE; `HealerDiagnostics` aus `HealingLog`.
- Analyzer (`dotnet run --project Analyzer -p:Platform=x64 -- <gml:id>`): Env `GML_PATH`, `DEEP`, `RING_DUMP`, …
- Diagnostik-Env (optional, Produktion aus): `DIAG_PLANARITY`, `CR_DEBUG`.

## Standardprüfung vor einem Commit

```powershell
dotnet build CityGmlHealer.slnx -c Debug -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Debug -p:Platform=x64
dotnet build CityGmlHealer.slnx -c Release -p:Platform=x64
dotnet test CityGmlHealer.Tests\CityGmlHealer.Tests.csproj -c Release -p:Platform=x64
.\tools\Test-CityGmlHealer.ps1 -TestDataPath 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein'
git diff --check
```

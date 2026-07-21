# Ehrliche Baseline: 14-Building TestKlein mit Produktions-Toleranzen.
# Usage:
#   .\tools\Benchmark-TestKlein14.ps1
#   .\tools\Benchmark-TestKlein14.ps1 -GmlPath 'E:\path\to\file.gml'
param(
    [string]$GmlPath = 'E:\Arbeit\Starkregenzwilling\LOD2_citygml\TestKlein\LoD2_33_416_5656_2_SN_BuildingPreferences_14_Buildings.gml',
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$tmp = Join-Path $env:TEMP ("CityGmlHealer_Bench14_" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tmp | Out-Null
Copy-Item $GmlPath (Join-Path $tmp 'bench.gml')

Write-Host "Benchmark folder: $tmp"
Write-Host "GML: $GmlPath"
Write-Host "Config: $Configuration  decimals=3 point=0.05 plane=0.02 functions=1000,1100,9998"
Write-Host ""

dotnet run --project (Join-Path $repo 'citygml2sqlite\citygml2sqlite.csproj') `
    -c $Configuration -p:Platform=x64 --no-launch-profile -- `
    $tmp `
    --decimals=3 `
    --point-threshold=0.05 `
    --plane-threshold=0.02 `
    --functions=1000,1100,9998 `
    --verify

$db = Join-Path $tmp 'BuildingParts.db'
if (-not (Test-Path $db)) {
    Write-Error "No database at $db"
}

# Summarize via small C# inline would need packages; use Process output above.
# Optional: sqlite query if Microsoft.Data.Sqlite available from built output.
$sqliteDll = Get-ChildItem (Join-Path $repo 'citygml2sqlite\bin') -Recurse -Filter 'Microsoft.Data.Sqlite.dll' |
    Where-Object { $_.FullName -match $Configuration -and $_.FullName -match 'net10' } |
    Select-Object -First 1

Write-Host ""
Write-Host "DB: $db"
Write-Host "Done. Inspect Buildings.IsValid / Surfaces GeometryType for Wall/Ground TIN=0 policy."
Write-Host "Keep this folder for comparison: $tmp"

param(
    [Parameter(Mandatory = $true)]
    [string]$TestDataPath,
    [int]$ExpectedBuildings = 14,
    [int]$ExpectedInputBuildingParts = 19,
    # Primaere Erfolgs-/Fehlermetrik seit der Building-weiten Heilung (Healer.Heal heilt ein ganzes
    # Building auf einmal, siehe CLAUDE.md): ein Building heilt oder scheitert als Ganzes.
    # Seit der Umstellung von SolidValidation.TryValidateNoOverlap auf exakte Int128-Ganzzahlarithmetik
    # (statt 5-Strahl-Konsens-Heuristik in `double`) deckt Invariante 5 vier vorher unentdeckte, aber
    # ECHTE Volumenueberlappungen auf (DESNALK0pF001iMM, DESNALK0pF001iaq, DESNALK0pF001gmt,
    # DESNALK0pF001hmm -- je per Bounding-Box-Ueberlappung UND exaktem Containment-Test verifiziert,
    # kein Randfall). Baseline entsprechend von 13/1 auf 9/5 Buildings abgesenkt, siehe DevelopmentLog.
    [int]$ExpectedHealedBuildings = 9,
    [int]$ExpectedFailedBuildings = 5,
    # Sekundaer/informativ: wie viele der urspruenglichen BuildingParts zu geheilten bzw.
    # fehlgeschlagenen Buildings gehoerten (abgeleitete Summen, keine eigene Erfolgsmetrik mehr).
    [int]$ExpectedHealedParts = 9,
    [int]$ExpectedFailedParts = 10,
    [int]$ExpectedOutputSolids = 9,
    # DESNALK0q80044Y6 (dieselbe bekannte, per Analyzer bestaetigte echte Volumenueberlappung, siehe
    # CLAUDE.md) scheitert seit der Stitching-Perfect-Matching-Ueberarbeitung (Party-Wall-Fix) bereits
    # waehrend StitchingAndBoundaryAlignment (odd-cycle in der Paritaetspropagation) statt erst bei der
    # nachgelagerten SolidValidation-Ueberlappungspruefung. Die vier neuen `solid-components-overlap`-
    # Funde kommen aus der exakten Containment-Pruefung (siehe oben).
    [string]$ExpectedFailureProfile = 'StitchingAndBoundaryAlignment|orientation-conflict=1;SolidValidation|solid-components-overlap=4',
    [int]$Decimals = 3,
    [double]$PointThreshold = 0.05,
    [double]$PlaneThreshold = 0.02,
    [string]$Functions = '1000,1100,9998'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$source = (Resolve-Path -LiteralPath $TestDataPath).Path
$temporary = Join-Path ([IO.Path]::GetTempPath()) ("CityGmlHealer-Test-" + [Guid]::NewGuid().ToString('N'))
$metricsPath = Join-Path $temporary 'metrics.json'

try {
    New-Item -ItemType Directory -Path $temporary | Out-Null
    Get-ChildItem -LiteralPath $source -Filter '*.gml' -File |
        Copy-Item -Destination $temporary

    & dotnet build (Join-Path $repository 'CityGmlHealer.slnx') -c Debug -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "Debug build failed with exit code $LASTEXITCODE." }

    & dotnet test (Join-Path $repository 'CityGmlHealer.Tests\CityGmlHealer.Tests.csproj') `
        -c Debug -p:Platform=x64 --no-build --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Unit/regression tests failed with exit code $LASTEXITCODE." }

    $arguments = @(
        'run', '--no-build', '--no-launch-profile', '-c', 'Debug', '-p:Platform=x64',
        '--project', (Join-Path $repository 'citygml2sqlite'), '--', $temporary,
        "--decimals=$Decimals", "--point-threshold=$PointThreshold",
        "--plane-threshold=$PlaneThreshold", "--functions=$Functions",
        "--metrics=$metricsPath", '--verify', '--obj'
    )
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Integration run failed with exit code $LASTEXITCODE." }

    if (-not (Test-Path -LiteralPath $metricsPath)) { throw 'Metrics report was not created.' }
    if (-not (Test-Path -LiteralPath (Join-Path $temporary 'BuildingParts.db'))) { throw 'Database was not created.' }

    $metrics = Get-Content -LiteralPath $metricsPath -Raw | ConvertFrom-Json
    if ($metrics.Workload.Buildings -ne $ExpectedBuildings) {
        throw "Expected $ExpectedBuildings buildings, got $($metrics.Workload.Buildings)."
    }
    if ($metrics.Workload.InputBuildingParts -ne $ExpectedInputBuildingParts) {
        throw "Expected $ExpectedInputBuildingParts BuildingParts, got $($metrics.Workload.InputBuildingParts)."
    }
    if ($metrics.Workload.HealedBuildings -ne $ExpectedHealedBuildings -or
        $metrics.Workload.FailedBuildings -ne $ExpectedFailedBuildings -or
        $metrics.Workload.OutputSolids -ne $ExpectedOutputSolids) {
        throw 'Healing result (Buildings) differs from the TestKlein baseline.'
    }
    if (($metrics.Workload.HealedBuildings + $metrics.Workload.FailedBuildings) -ne
        $metrics.Workload.Buildings) {
        throw 'Not every Building reached a terminal healed/failed state.'
    }
    if ($metrics.Workload.HealedInputBuildingParts -ne $ExpectedHealedParts -or
        $metrics.Workload.FailedInputBuildingParts -ne $ExpectedFailedParts) {
        throw 'Healing result (BuildingParts, informational) differs from the TestKlein baseline.'
    }
    if (($metrics.Workload.HealedInputBuildingParts + $metrics.Workload.FailedInputBuildingParts) -ne
        $metrics.Workload.InputBuildingParts) {
        throw 'Not every input BuildingPart reached a terminal healed/failed state.'
    }
    if ($metrics.Workload.SourceObjFiles -ne $metrics.Workload.InputBuildingParts) {
        throw 'Source OBJ count differs from input BuildingPart count.'
    }

    $actualFailures = @{}
    foreach ($failure in $metrics.HealingFailures) {
        $actualFailures["$($failure.Phase)|$($failure.Reason)"] = [long]$failure.Count
    }
    $expectedFailures = @{}
    foreach ($entry in ($ExpectedFailureProfile -split ';' | Where-Object { $_ })) {
        $separator = $entry.LastIndexOf('=')
        if ($separator -le 0) { throw "Invalid failure-profile entry: $entry" }
        $expectedFailures[$entry.Substring(0, $separator)] = [long]$entry.Substring($separator + 1)
    }
    $actualFailureJson = $actualFailures | ConvertTo-Json -Compress
    $expectedFailureJson = $expectedFailures | ConvertTo-Json -Compress
    if ($actualFailures.Count -ne $expectedFailures.Count -or
        @($expectedFailures.Keys | Where-Object {
            -not $actualFailures.ContainsKey($_) -or $actualFailures[$_] -ne $expectedFailures[$_]
        }).Count -ne 0) {
        throw "Healing failure profile differs. Expected $expectedFailureJson, got $actualFailureJson."
    }

    [pscustomobject]@{
        Buildings = $metrics.Workload.Buildings
        HealedBuildings = $metrics.Workload.HealedBuildings
        FailedBuildings = $metrics.Workload.FailedBuildings
        InputBuildingParts = $metrics.Workload.InputBuildingParts
        HealedParts = $metrics.Workload.HealedInputBuildingParts
        FailedParts = $metrics.Workload.FailedInputBuildingParts
        OutputSolids = $metrics.Workload.OutputSolids
        FailureProfile = $actualFailureJson
        ElapsedMilliseconds = [math]::Round($metrics.Runtime.ElapsedMilliseconds, 2)
        PeakWorkingSetMB = [math]::Round($metrics.Runtime.PeakWorkingSetBytes / 1MB, 2)
        AllocatedMB = [math]::Round($metrics.Runtime.AllocatedBytes / 1MB, 2)
    } | Format-List

    $metrics.BatchPhases |
        Sort-Object ElapsedMilliseconds -Descending |
        Select-Object Phase, Calls,
            @{Name='ElapsedMs';Expression={[math]::Round($_.ElapsedMilliseconds, 2)}},
            @{Name='AllocatedMB';Expression={[math]::Round($_.AllocatedBytes / 1MB, 2)}} |
        Format-Table -AutoSize

    $metrics.HealingPhases |
        Sort-Object ElapsedMilliseconds -Descending |
        Select-Object Phase, Calls,
            @{Name='ElapsedMs';Expression={[math]::Round($_.ElapsedMilliseconds, 2)}},
            @{Name='AllocatedMB';Expression={[math]::Round($_.AllocatedBytes / 1MB, 2)}} |
        Format-Table -AutoSize
}
finally {
    if (Test-Path -LiteralPath $temporary) {
        $resolvedTemporary = (Resolve-Path -LiteralPath $temporary).Path
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
        if (-not $resolvedTemporary.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to remove directory outside the system temp path: $resolvedTemporary"
        }
        Remove-Item -LiteralPath $resolvedTemporary -Recurse -Force
    }
}

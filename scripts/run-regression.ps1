<#
.SYNOPSIS
  Full regression: build without warnings, unit tests, game targets, then every scenario in turn.
  Required before a stage commit and after a game update. Exit code 0 only if everything passed.

.EXAMPLE
  .\scripts\run-regression.ps1                   # without the BirthAndDeath module
  .\scripts\run-regression.ps1 -BirthAndDeath    # with it
  .\scripts\run-regression.ps1 -Only trade,army
#>
param(
    [switch]$BirthAndDeath,
    [string[]]$Only = @('move', 'trade', 'army', 'behaviors', 'captive', 'hostile', 'screens', 'talks', 'garrison', 'clan', 'battle', 'soak')
)
$Only = @($Only | ForEach-Object { $_ -split ',' })  # powershell -File passes a list as one string
$root = Split-Path $PSScriptRoot
$results = New-Object System.Collections.Generic.List[string]
$ok = $true

function Invoke-Step($name, [scriptblock]$action) {
    Write-Host "== $name"
    & $action | Out-Host
    $good = $LASTEXITCODE -eq 0
    $results.Add($(if ($good) { "PASSED $name" } else { "FAILED $name" }))
    $good
}

$sln = Join-Path $root 'MbMultiplayer.sln'
$ok = Invoke-Step 'Release build' { dotnet build $sln -c Release -warnaserror -v quiet --nologo }
if ($ok) { $ok = Invoke-Step 'Debug build' { dotnet build $sln -c Debug -warnaserror -v quiet --nologo } }  # last: this one is tested
if ($ok) { $ok = Invoke-Step 'unit tests' { dotnet test $sln -c Debug --no-build -v quiet --nologo } }
if ($ok) { $ok = Invoke-Step 'game targets' { powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'check-targets.ps1') } }
if ($ok) {
    foreach ($scenario in $Only) {
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'run-scenario.ps1'), $scenario)
        if ($BirthAndDeath) { $arguments += '-BirthAndDeath' }
        if (-not (Invoke-Step $scenario { powershell.exe @arguments })) { $ok = $false }
    }
}
Write-Host ''
$results | ForEach-Object { Write-Host $_ }
if ($ok) { exit 0 } else { exit 1 }

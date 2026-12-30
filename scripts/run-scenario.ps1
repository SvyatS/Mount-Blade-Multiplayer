<#
.SYNOPSIS
  Runs one test scenario with two copies of the game (host + client) and judges it by their logs.

.DESCRIPTION
  Needs a Debug build and Steam running. Takes over two game windows for a few minutes.
  Logs of both copies and a summary go to artifacts/runs/<time>-<scenario>/. Exit code: 0 passed, 1 failed.
  The run fails on: a failed or missing CHECK, a scenario that did not finish, a missing game target,
  an unexpected ERROR line, a desync that is not in $knownDesyncs, a crash or a hang.

.EXAMPLE
  .\scripts\run-scenario.ps1 trade
  .\scripts\run-scenario.ps1 soak -BirthAndDeath
#>
param(
    [Parameter(Mandatory)][ValidateSet('move', 'trade', 'army', 'behaviors', 'soak', 'battle', 'captive', 'hostile', 'screens', 'talks', 'garrison', 'clan')][string]$Scenario,
    [string]$Save = 'mbmp-test-session',
    [string]$PlayerId = 'test-returning',
    [switch]$BirthAndDeath,
    [hashtable]$HostVars = @{},
    [hashtable]$ClientVars = @{}
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$gameLogs = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Mount and Blade II Bannerlord\Logs\MbMultiplayer'

# Name in the "[Dev] SCENARIO" line, variables of each side, time limit in seconds from the start.
$definitions = @{
    move      = @{ Name = 'Move';      Limit = 540; Host = @{ MBMP_HOST_TIME = 'fast'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_MOVE = '1' } }
    trade     = @{ Name = 'Trade';     Limit = 600; Host = @{ MBMP_HOST_TIME = 'fast'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_TRADE = '1' } }
    army      = @{ Name = 'Army';      Limit = 540; Host = @{ MBMP_HOST_TIME = 'fast'; MBMP_DEV_ARMY = '1'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_ARMY = '1' } }
    # No MBMP_HOST_TIME: the host sits in a menu and its clock must run by itself (HostClock).
    behaviors = @{ Name = 'Behaviors'; Limit = 540; Host = @{ MBMP_DEV_BEHAVIORS = '1'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_BEHAVIORS = '1' } }
    soak      = @{ Name = 'Soak';      Limit = 900; Host = @{ MBMP_HOST_TIME = 'fast' }; Client = @{ MBMP_CLIENT_SOAK = '600' } }
    captive   = @{ Name = 'Captive';   Limit = 480; Host = @{ MBMP_HOST_TIME = 'play'; MBMP_DEV_CAPTIVE = '1' }; Client = @{ MBMP_CLIENT_CAPTIVE = '1' } }
    hostile   = @{ Name = 'Hostile';   Limit = 600; Host = @{ MBMP_HOST_TIME = 'play'; MBMP_DEV_HOSTILE = '1' }; Client = @{ MBMP_CLIENT_HOSTILE = '1' } }
    screens   = @{ Name = 'Screens';   Limit = 420; Host = @{ MBMP_HOST_TIME = 'play'; MBMP_DEV_SCREENS = '1'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_SCREENS = '1' } }
    talks     = @{ Name = 'Talks';     Limit = 420; Host = @{ MBMP_HOST_TIME = 'play'; MBMP_DEV_TALKS = '1'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_TALKS = '1' } }
    garrison  = @{ Name = 'Garrison';  Limit = 480; Host = @{ MBMP_HOST_TIME = 'play'; MBMP_DEV_GARRISON = '1'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_GARRISON = '1' } }
    clan      = @{ Name = 'Clan';      Limit = 540; Host = @{ MBMP_HOST_TIME = 'fast'; MBMP_DEV_CLAN = '1'; MBMP_PROTECT = '1' }; Client = @{ MBMP_CLIENT_CLAN = '1' } }
    # Spike S6: network battles of three sizes; the host's campaign keeps running meanwhile (HostClock).
    battle    = @{ Name = 'Battle';    Limit = 600; Host = @{ MBMP_S6 = '100,250,500' }; Client = @{ MBMP_S6 = '100,250,500' } }
}
$d = $definitions[$Scenario]

# Desyncs with a known, harmless cause (docs/PLAN.md, M2): repaired by the host's resend.
$knownDesyncs = @(
    'Equipment\._itemSlots: element 4',         # a load-time behavior gives a hero a banner on the client
    '_selectedSimulationTroop'
)

$common = @{ MBMP_QUIT_WHEN_DONE = '1' }
function Join-Table($a, $b, $c) { $r = @{}; foreach ($t in $a, $b, $c) { foreach ($k in $t.Keys) { $r[$k] = $t[$k] } }; $r }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$suffix = if ($BirthAndDeath) { '-bd' } else { '' }
$out = Join-Path $root "artifacts\runs\$stamp-$Scenario$suffix"
New-Item -ItemType Directory -Force $out | Out-Null

$launch = Join-Path $PSScriptRoot 'launch.ps1'
$hostGame = & $launch -HostSave $Save -PlayerId 'host-test' -QuitAfter $d.Limit -BirthAndDeath:$BirthAndDeath -PassThru -Vars (Join-Table $common $d.Host $HostVars)
$closeDialog = Join-Path $PSScriptRoot 'close-mod-dialog.ps1'
& $closeDialog -ProcessId $hostGame.Id -Seconds 12  # both starting at once compete for the shared engine config
$clientGame = & $launch -Join '127.0.0.1:7777' -PlayerId $PlayerId -Name 'Aldric' -QuitAfter ($d.Limit - 20) -BirthAndDeath:$BirthAndDeath -PassThru -Vars (Join-Table $common $d.Client $ClientVars)
Write-Output "$Scenario$suffix`: host pid $($hostGame.Id), client pid $($clientGame.Id), up to $($d.Limit) s"
& $closeDialog -ProcessId $clientGame.Id -Seconds 12

$failures = New-Object System.Collections.Generic.List[string]
$deadline = (Get-Date).AddSeconds($d.Limit + 60)
# A running copy writes to its log every few seconds; a crashed or hung one falls silent but may
# never exit, because the game's own crash watchdog keeps it.
$silence = 90
$engineLogs = Join-Path $env:ProgramData 'Mount and Blade II Bannerlord\logs'
$stacksTool = Join-Path $root 'tools\CrashStacks'
function Test-Crashed($game) {
    $file = Join-Path $engineLogs "watchdog_log_$($game.Id).txt"
    (Test-Path $file) -and [bool](Select-String -Path $file -SimpleMatch 'Crash occurred' -Quiet)
}
foreach ($game in $clientGame, $hostGame) {
    while (-not $game.WaitForExit(2000)) {
        $log = Get-ChildItem $gameLogs -Filter "*-$($game.Id).log" | Select-Object -Last 1
        $lastSign = if ($log) { $log.LastWriteTime } else { $game.StartTime }
        $silent = ((Get-Date) - $lastSign).TotalSeconds
        $crashed = Test-Crashed $game
        if (-not $crashed -and $silent -lt $silence -and (Get-Date) -lt $deadline) { continue }
        $what = if ($crashed) { 'crashed' } else { "hung (silent for $([int]$silent) s)" }
        $stacks = Join-Path $out "stacks-$($game.Id).txt"
        dotnet run --project $stacksTool -c Release -- $game.Id | Out-File $stacks -Encoding utf8
        $failures.Add("pid $($game.Id) $what and was stopped; its stacks: $stacks")
        $watchdogs = @(Get-CimInstance Win32_Process -Filter "Name = 'Watchdog.exe' AND ParentProcessId = $($game.Id)")
        Stop-Process -Id $game.Id -Force -ErrorAction SilentlyContinue
        foreach ($w in $watchdogs) { Stop-Process -Id $w.ProcessId -Force -ErrorAction SilentlyContinue }
        $game.WaitForExit(10000) | Out-Null
        break
    }
}

function Read-Log($game, $side) {
    $file = Get-ChildItem $gameLogs -Filter "*-$($game.Id).log" | Sort-Object LastWriteTime | Select-Object -Last 1
    if (-not $file) { $failures.Add("$side`: no log (the mod did not load)"); return @() }
    Copy-Item $file.FullName (Join-Path $out "$side.log")
    [IO.File]::ReadAllLines($file.FullName)
}
$logs = [ordered]@{ host = @(Read-Log $hostGame 'host'); client = @(Read-Log $clientGame 'client') }

$warnings = New-Object System.Collections.Generic.List[string]
$known = 0
foreach ($side in $logs.Keys) {
    $lines = $logs[$side]
    if ($lines.Count -eq 0) { continue }
    if (-not ($lines -match '\[Targets\] Found')) { $failures.Add("$side`: no target report") }
    if (-not ($lines -match '\[Session\] Reset: shutdown')) {
        $failures.Add("$side`: no clean shutdown (crash?)")
        $last = @($lines -match '\] \[Exception\]') | Select-Object -Last 1  # its stack follows in the log
        if ($last) { $failures.Add("$side`: last new exception: $last") }
    }
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ($line -notmatch '^\S+ \[ERROR\] ') { continue }
        if ($line -match '\[Watchdog\]') {
            # Loading a campaign blocks the main thread for a while; a stall in the running game does not.
            $stack = ($lines[($i + 1)..([Math]::Min($i + 45, $lines.Count - 1))] | Where-Object { $_ -match '^\s+at ' }) -join "`n"
            if ($stack -match 'GameLoadingState|LoadingState\.OnTick') { continue }
            $warnings.Add("$side`: $line"); continue
        }
        if ($line -match '\[Check\] DESYNC') { $warnings.Add("$side`: $line"); continue }  # its detail line decides
        # The host was already about to send this one: it says nothing about a lasting difference.
        if ($line -match '\[Check\].*\(host: not clean\)') { $warnings.Add("$side`: $line"); continue }
        if ($line -match '\[Check\]') {
            if ($knownDesyncs | Where-Object { $line -match $_ }) { $known++ } else { $failures.Add("$side`: $line") }
            continue
        }
        $failures.Add("$side`: $line")
    }
}
$client = $logs['client']
$passed = @($client -match '\] \[Dev\] \w+ CHECK PASS').Count
foreach ($line in @($client -match '\] \[Dev\] \w+ CHECK FAIL')) { $failures.Add($line) }
if (-not ($client -match "\[Dev\] SCENARIO $($d.Name) finished")) { $failures.Add('the scenario did not finish') }
elseif ($passed -eq 0) { $failures.Add('no checks ran') }

$verdict = if ($failures.Count -eq 0) { 'PASSED' } else { 'FAILED' }
$summary = @("$verdict $Scenario$suffix`: $passed checks passed, $($failures.Count) failure(s), $known known desync(s), $($warnings.Count) warning(s)")
$summary += $failures | Select-Object -First 40 | ForEach-Object { "  FAIL $($_.Substring(0, [Math]::Min(400, $_.Length)))" }
$summary += "  logs: $out"
[IO.File]::WriteAllLines((Join-Path $out 'summary.txt'), [string[]]($summary + ($warnings | ForEach-Object { "  warn $_" })))
$summary
if ($failures.Count -gt 0) { exit 1 } else { exit 0 }

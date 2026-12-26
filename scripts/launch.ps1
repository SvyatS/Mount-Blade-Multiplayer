<#
.SYNOPSIS
  Launches a Bannerlord instance with MbMultiplayer, bypassing the launcher.

.EXAMPLE
  .\scripts\launch.ps1                                  # normal start, use the Co-op menu buttons
  .\scripts\launch.ps1 -PlayerId p2 -Name Second        # second instance on the same PC (different player)
  .\scripts\launch.ps1 -HostSave save008                # auto-host a save
  .\scripts\launch.ps1 -Join 127.0.0.1:7777 -PlayerId p2  # auto-join
  .\scripts\launch.ps1 -HostSave save008 -BirthAndDeath   # with the official BirthAndDeath module (both players need it)
  .\scripts\launch.ps1 -HostSave save008 -Vars @{ MBMP_HOST_TIME = 'fast' }  # any MBMP_* variable (CLAUDE.md)
#>
param(
    [string]$HostSave,
    [string]$Join,
    [string]$PlayerId,
    [string]$Name,
    [int]$QuitAfter = 0,
    [switch]$BirthAndDeath,
    [hashtable]$Vars = @{},
    [switch]$PassThru,  # return the process object (run-scenario.ps1)
    [string]$GameFolder = "E:\SteamLibrary\steamapps\common\Mount & Blade II Bannerlord"
)

$bin = Join-Path $GameFolder "bin\Win64_Shipping_Client"
$official = if ($BirthAndDeath) { '*BirthAndDeath' } else { '' }
$modules = "/singleplayer _MODULES_*Native*SandBoxCore*Sandbox*StoryMode$official*MbMultiplayer*_MODULES_"

# Environment variables are inherited by the game process and read by DevAutomation / LocalPlayer.
$environment = @{ MBMP_HOST = $HostSave; MBMP_JOIN = $Join; MBMP_PLAYER_ID = $PlayerId; MBMP_PLAYER_NAME = $Name }
if ($QuitAfter -gt 0) { $environment.MBMP_QUIT_AFTER = "$QuitAfter" }
foreach ($k in $Vars.Keys) { $environment[$k] = $Vars[$k] }

# All instances share engine_config.txt. The game sets "safely_exited = 0" while running and 1 on a
# clean exit, so a second instance started while the first runs would stop at the "Safe Mode" prompt.
$engineConfig = Join-Path ([Environment]::GetFolderPath('MyDocuments')) "Mount and Blade II Bannerlord\Configs\engine_config.txt"
if (Test-Path $engineConfig) {
    $text = [IO.File]::ReadAllText($engineConfig)
    $fixed = $text -replace 'safely_exited = 0', 'safely_exited = 1'
    if ($fixed -ne $text) { [IO.File]::WriteAllText($engineConfig, $fixed) }
}

foreach ($k in $environment.Keys) { if ($environment[$k]) { Set-Item "env:$k" $environment[$k] } }
try {
    $p = Start-Process -FilePath (Join-Path $bin "Bannerlord.exe") -ArgumentList $modules -WorkingDirectory $bin -PassThru
    if ($PassThru) { $p } else { Write-Output "Started Bannerlord, pid $($p.Id)" }
}
finally {
    foreach ($k in $environment.Keys) { Remove-Item "env:$k" -ErrorAction SilentlyContinue }
}

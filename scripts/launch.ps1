<#
.SYNOPSIS
  Launches a Bannerlord instance with MbMultiplayer, bypassing the launcher.

.EXAMPLE
  .\scripts\launch.ps1                                  # normal start, use the Co-op menu buttons
  .\scripts\launch.ps1 -PlayerId p2 -Name Second        # second instance on the same PC (different player)
  .\scripts\launch.ps1 -HostSave save008                # auto-host a save
  .\scripts\launch.ps1 -Join 127.0.0.1:7777 -PlayerId p2  # auto-join
#>
param(
    [string]$HostSave,
    [string]$Join,
    [string]$PlayerId,
    [string]$Name,
    [int]$QuitAfter = 0,
    [string]$GameFolder = "E:\SteamLibrary\steamapps\common\Mount & Blade II Bannerlord"
)

$bin = Join-Path $GameFolder "bin\Win64_Shipping_Client"
$modules = '/singleplayer _MODULES_*Native*SandBoxCore*Sandbox*StoryMode*MbMultiplayer*_MODULES_'

# Environment variables are inherited by the game process and read by DevAutomation / LocalPlayer.
$vars = @{ MBMP_HOST = $HostSave; MBMP_JOIN = $Join; MBMP_PLAYER_ID = $PlayerId; MBMP_PLAYER_NAME = $Name }
if ($QuitAfter -gt 0) { $vars.MBMP_QUIT_AFTER = "$QuitAfter" }

# All instances share engine_config.txt. The game sets "safely_exited = 0" while running and 1 on a
# clean exit, so a second instance started while the first runs would stop at the "Safe Mode" prompt.
$engineConfig = Join-Path ([Environment]::GetFolderPath('MyDocuments')) "Mount and Blade II Bannerlord\Configs\engine_config.txt"
if (Test-Path $engineConfig) {
    $text = [IO.File]::ReadAllText($engineConfig)
    $fixed = $text -replace 'safely_exited = 0', 'safely_exited = 1'
    if ($fixed -ne $text) { [IO.File]::WriteAllText($engineConfig, $fixed) }
}

foreach ($k in $vars.Keys) { if ($vars[$k]) { Set-Item "env:$k" $vars[$k] } }
try {
    $p = Start-Process -FilePath (Join-Path $bin "Bannerlord.exe") -ArgumentList $modules -WorkingDirectory $bin -PassThru
    Write-Output "Started Bannerlord, pid $($p.Id)"
}
finally {
    foreach ($k in $vars.Keys) { Remove-Item "env:$k" -ErrorAction SilentlyContinue }
}

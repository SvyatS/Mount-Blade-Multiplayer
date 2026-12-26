<#
.SYNOPSIS
  Checks, without starting the game, that every game member the mod names still exists (GameTargets.Verify):
  Harmony targets, guards, reflection members, replication rules. Run after a build or a game update.
  Needs Windows PowerShell 5.1 (.NET Framework, like the game). Exit code 1 if something is missing.
#>
param(
    [string]$GameFolder = "E:\SteamLibrary\steamapps\common\Mount & Blade II Bannerlord",
    [switch]$List  # also print every target found
)

if ($PSVersionTable.PSEdition -eq 'Core') {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -GameFolder $GameFolder -List:$List
    exit $LASTEXITCODE
}
$ErrorActionPreference = 'Stop'
$code = @'
using System; using System.IO; using System.Reflection;
public static class MbmpResolver {
    public static string[] Folders;
    public static void Install(string[] folders) { Folders = folders; AppDomain.CurrentDomain.AssemblyResolve += Resolve; }
    static Assembly Resolve(object sender, ResolveEventArgs e) {
        string name = new AssemblyName(e.Name).Name + ".dll";
        foreach (string f in Folders) { string p = Path.Combine(f, name); if (File.Exists(p)) return Assembly.LoadFrom(p); }
        return null;
    }
}
'@
Add-Type -TypeDefinition $code
$sub = 'bin\Win64_Shipping_Client'
$folders = @("$GameFolder\Modules\MbMultiplayer\$sub", "$GameFolder\$sub") +
    ('SandBox', 'StoryMode', 'SandBoxCore', 'Native' | ForEach-Object { "$GameFolder\Modules\$_\$sub" })
[MbmpResolver]::Install($folders)
foreach ($dll in "$GameFolder\$sub\TaleWorlds.CampaignSystem.dll", "$GameFolder\Modules\SandBox\$sub\SandBox.dll",
                 "$GameFolder\Modules\SandBox\$sub\SandBox.View.dll", "$GameFolder\Modules\StoryMode\$sub\StoryMode.dll") {
    [void][Reflection.Assembly]::LoadFrom($dll)
}
$mod = [Reflection.Assembly]::LoadFrom("$GameFolder\Modules\MbMultiplayer\$sub\MbMultiplayer.dll")
$static = [Reflection.BindingFlags]'Static,Public,NonPublic'
$missing = $mod.GetType('MbMultiplayer.Diagnostics.GameTargets').GetMethod('Verify', $static).Invoke($null, @())
$total = $mod.GetType('MbMultiplayer.Diagnostics.GameApi').GetProperty('Total', $static).GetValue($null)
"Found $($total - $missing.Length) of $total game targets"
if ($List) { $mod.GetType('MbMultiplayer.Diagnostics.GameApi').GetProperty('All', $static).GetValue($null) }
$missing | ForEach-Object { "MISSING $_" }
if ($missing.Length -gt 0 -or $total -lt 100) { exit 1 }

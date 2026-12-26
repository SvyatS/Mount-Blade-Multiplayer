<#
.SYNOPSIS
  Presses OK in the game's "Mod change detected" message of one process, if it appears in time.
  The engine shows it before any mod code runs whenever the set of modules differs from the last start
  (for example with and without BirthAndDeath), and waits forever. Other windows are left alone.
#>
param(
    [Parameter(Mandatory)][int]$ProcessId,
    [int]$Seconds = 12
)
if (-not ('MbmpDialog' -as [type])) {
    Add-Type @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class MbmpDialog {
    delegate bool Callback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback callback, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string type, string text);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    public static bool Close(uint process) {
        bool found = false;
        EnumWindows((window, data) => {
            uint pid; GetWindowThreadProcessId(window, out pid);
            if (pid != process) return true;
            var text = new StringBuilder(200); GetWindowText(window, text, 200);
            if (text.ToString() != "Mod change detected") return true;
            IntPtr button = FindWindowEx(window, IntPtr.Zero, "Button", null);
            if (button != IntPtr.Zero) { PostMessage(button, 0x00F5, IntPtr.Zero, IntPtr.Zero); found = true; } // BM_CLICK
            return !found;
        }, IntPtr.Zero);
        return found;
    }
}
"@
}
$until = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $until) {
    if ([MbmpDialog]::Close([uint32]$ProcessId)) { Write-Output "pid $ProcessId`: closed the 'Mod change detected' message" }
    Start-Sleep -Milliseconds 500
}

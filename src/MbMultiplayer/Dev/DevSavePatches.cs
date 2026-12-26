using HarmonyLib;
using System;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// An unattended host (MBMP_HOST) never autosaves: a test run must not overwrite the user's own
    /// autosaves. MBMP_SAVE_AS still saves under its own name.
    /// </summary>
    [HarmonyPatch(typeof(SaveHandler))]
    internal static class DevSavePatches
    {
        private static readonly bool Unattended = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MBMP_HOST"));

        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveHandler.SignalAutoSave))]
        private static bool Signal() => !Unattended;

        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveHandler.ForceAutoSave))]
        private static bool Force() => !Unattended;
    }
}

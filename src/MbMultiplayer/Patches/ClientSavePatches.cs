using HarmonyLib;
using MbMultiplayer.Session;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Library;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// A co-op client holds a copy of the host's world; saving it would only create stale saves of
    /// someone else's campaign. The host owns persistence. All save entry points go through SaveHandler.
    /// </summary>
    [HarmonyPatch(typeof(SaveHandler))]
    internal static class ClientSavePatches
    {
        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveHandler.SaveAs))]
        private static bool SaveAs() => AllowSave("save");

        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveHandler.QuickSaveCurrentGame))]
        private static bool QuickSave() => AllowSave("quick save");

        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveHandler.SignalAutoSave))]
        private static bool SignalAutoSave() => AllowSave(null);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveHandler.ForceAutoSave))]
        private static bool ForceAutoSave() => AllowSave(null);

        /// <param name="what">Shown to the player for explicit saves; null for silent autosaves.</param>
        private static bool AllowSave(string what)
        {
            if (CoopSession.Role != CoopRole.Client) return true;

            ModLog.Info($"[Save] Blocked {what ?? "autosave"} on a co-op client");
            if (what != null)
            {
                InformationManager.DisplayMessage(new InformationMessage("Saving is done by the host in co-op."));
            }
            return false;
        }
    }
}

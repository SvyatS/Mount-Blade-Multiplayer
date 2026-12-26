using HarmonyLib;
using MbMultiplayer.Session;
using TaleWorlds.CampaignSystem.ViewModelCollection;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Client side: the campaign options (difficulty, birth and death with the official BirthAndDeath
    /// module...) are part of the host's world. They arrive by replication; the client's options screen
    /// only shows them.
    /// </summary>
    [HarmonyPatch(typeof(CampaignOptionItemVM), nameof(CampaignOptionItemVM.RefreshDisabledStatus))]
    internal static class ClientOptionsPatches
    {
        // Replaces the original: it may also write a "value if disabled" into the options.
        private static bool Prefix(CampaignOptionItemVM __instance)
        {
            if (CoopSession.Role != CoopRole.Client) return true;
            __instance.IsDisabled = true;
            return false;
        }
    }
}

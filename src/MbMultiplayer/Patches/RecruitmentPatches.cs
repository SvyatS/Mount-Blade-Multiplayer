using HarmonyLib;
using MbMultiplayer.Session;
using MbMultiplayer.Trade;
using TaleWorlds.CampaignSystem.ViewModelCollection.GameMenu.Recruitment;

namespace MbMultiplayer.Patches
{
    /// <summary>Client: the recruitment screen's Done hires through the host (ClientRecruitment, M2.5c).</summary>
    [HarmonyPatch(typeof(RecruitmentVM), "OnDone")]
    internal static class RecruitmentPatches
    {
        private static bool Prefix(RecruitmentVM __instance)
        {
            if (CoopSession.Role != CoopRole.Client) return true;
            ClientRecruitment.Done(__instance);
            return false;
        }
    }
}

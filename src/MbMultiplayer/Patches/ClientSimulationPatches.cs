using HarmonyLib;
using MbMultiplayer.Session;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// A co-op client never simulates the campaign: AI, economy, movement and the clock all run on the
    /// host only, and the client applies the host's state (ClientReplicator). Running both would make
    /// the two worlds drift apart. MapState calls these two methods every map frame.
    /// </summary>
    [HarmonyPatch(typeof(Campaign))]
    internal static class ClientSimulationPatches
    {
        [HarmonyPrefix]
        [HarmonyPatch("RealTick")]
        private static bool RealTick() => CoopSession.Role != CoopRole.Client;

        [HarmonyPrefix]
        [HarmonyPatch("Tick")]
        private static bool Tick() => CoopSession.Role != CoopRole.Client;
    }
}

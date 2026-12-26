using MbMultiplayer.Diagnostics;
using HarmonyLib;
using MbMultiplayer.Session;
using System;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Host side: the party AI (Campaign.PartiesThink: every party's decisions and its navigation
    /// towards its order) runs from LateAITick, after Campaign.Tick, with the tick's dt. Campaign.Tick
    /// sets dt to 0 when the main party is in a game menu that is not a wait menu, so in single player
    /// the AI never thinks there (time is stopped anyway). In co-op the clock keeps running while the
    /// host is in a menu (R9), and no party in the world would think: the M2.3 tests showed a remote
    /// party ignoring its orders, and every party's AI timer frozen, for minutes.
    ///
    /// So the host remembers each tick's dt and, at the start of the next frame, runs PartiesThink
    /// itself for a tick that had time but no thinking.
    ///
    /// The same zeroed dt also skips the hourly AI decisions (CampaignPeriodicEventManager.
    /// TickPartialHourlyAi → AiPartyThinkBehavior.PartyHourlyAiTick: what a party wants to do next).
    /// Found in the M2.1b tests: lords called into a remote player's army never set out — no party in
    /// the world chose a new objective while the host sat in a menu. The host runs those too, first,
    /// as Campaign.Tick would (CampaignTime.DeltaTime still holds the skipped tick's time).
    /// </summary>
    [UsesGameApi]
    [HarmonyPatch(typeof(Campaign))]
    internal static class HostAiTickPatches
    {
        private static readonly AccessTools.FieldRef<Campaign, float> Dt = GameApi.FieldRef<Campaign, float>("_dt");
        private static readonly Action<Campaign, float> PartiesThink =
            GameApi.Delegate<Action<Campaign, float>>(GameApi.Method(typeof(Campaign), "PartiesThink"));
        private static readonly AccessTools.FieldRef<Campaign, CampaignPeriodicEventManager> PeriodicEvents =
            GameApi.FieldRef<Campaign, CampaignPeriodicEventManager>("_campaignPeriodicEventManager");
        private static readonly Action<CampaignPeriodicEventManager> TickPartialHourlyAi =
            GameApi.Delegate<Action<CampaignPeriodicEventManager>>(GameApi.Method(typeof(CampaignPeriodicEventManager), "TickPartialHourlyAi"));

        private static int _tick = -1, _thoughtTick = -1, _decidedTick = -1;
        private static float _tickDt;

        /// <summary>Ticks the mod had to think for (diagnostics).</summary>
        public static long ExtraThinks { get; private set; }

        /// <summary>Ticks the mod ran the hourly AI decisions for (diagnostics).</summary>
        public static long ExtraDecisions { get; private set; }

        [HarmonyPrefix]
        [HarmonyPatch("Tick")]
        private static void BeforeTick(Campaign __instance)
        {
            _tick = __instance.CurrentTickCount + 1; // Tick increments it first
            _tickDt = Dt(__instance);
        }

        [HarmonyPrefix]
        [HarmonyPatch("PartiesThink")]
        private static void Thinking(Campaign __instance) => _thoughtTick = __instance.CurrentTickCount;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CampaignPeriodicEventManager), "TickPartialHourlyAi")]
        private static void Deciding() => _decidedTick = Campaign.Current?.CurrentTickCount ?? -1;

        /// <summary>Called at the start of every frame on the host, after the previous frame's ticks.</summary>
        public static void EnsureThought()
        {
            Campaign campaign = Campaign.Current;
            if (campaign == null || CoopSession.Role != CoopRole.Host) return;
            if (_tickDt <= 0f || _tick != campaign.CurrentTickCount || _thoughtTick == _tick) return;

            campaign.WaitAsyncTasks(); // the map screen's AI task must not run concurrently
            if (_thoughtTick == _tick) return;
            if (_decidedTick != _tick)
            {
                TickPartialHourlyAi(PeriodicEvents(campaign));
                ExtraDecisions++;
            }
            PartiesThink(campaign, _tickDt);
            ExtraThinks++;
        }
    }
}

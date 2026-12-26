using HarmonyLib;
using MbMultiplayer.Session;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameComponents;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Host side, temporary until encounters with remote players exist (decision of 2026-10-15):
    /// remote players' parties take part in no game encounter. They enter settlements through
    /// RemoteEncounters (M2.5) and otherwise stop at the gate; nobody (AI or the host) can start a
    /// battle with them, and the AI does not choose them as targets. Their own AI makes no decisions
    /// (RemotePlayers), like the host's main party.
    /// </summary>
    [HarmonyPatch]
    internal static class RemotePartyPatches
    {
        /// <summary>
        /// A remote party reaching its target starts no game encounter: it enters a settlement it may
        /// enter (RemoteEncounters), and otherwise stops.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(EncounterManager), nameof(EncounterManager.HandleEncounterForMobileParty))]
        private static bool HandleEncounter(MobileParty mobileParty, float dt)
        {
            if (!RemotePlayers.IsRemoteParty(mobileParty)) return true;
            RemoteEncounters.Handle(mobileParty, dt);
            return false;
        }

        /// <summary>Anyone reaching a remote party (AI or the host's main party) starts no encounter.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MobileParty), nameof(MobileParty.OnPartyInteraction))]
        private static bool PartyInteraction(MobileParty __instance, MobileParty engagingParty) =>
            !RemotePlayers.IsRemoteParty(__instance) && !RemotePlayers.IsRemoteParty(engagingParty) && !HostClock.IsHostPartyFrozen(__instance);

        /// <summary>Last line: no battle with a remote party, whoever starts it.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(EncounterManager), nameof(EncounterManager.StartPartyEncounter))]
        private static bool StartPartyEncounter(PartyBase attackerParty, PartyBase defenderParty) =>
            !RemotePlayers.IsRemoteParty(attackerParty) && !RemotePlayers.IsRemoteParty(defenderParty) &&
            !HostClock.IsHostPartyFrozen(defenderParty?.MobileParty);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(EncounterManager), nameof(EncounterManager.StartSettlementEncounter))]
        private static bool StartSettlementEncounter(MobileParty attackerParty) => !RemotePlayers.IsRemoteParty(attackerParty);

        /// <summary>Like the main party: a remote party never takes the initiative (attack, flee) on its own.</summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(DefaultMobilePartyAIModel), nameof(DefaultMobilePartyAIModel.ShouldPartyCheckInitiativeBehavior))]
        private static void CheckInitiative(MobileParty mobileParty, ref bool __result)
        {
            if (__result && RemotePlayers.IsRemoteParty(mobileParty)) __result = false;
        }

        /// <summary>
        /// The daily AI diplomacy (join or leave a kingdom, defect, declare war, make peace) skips only
        /// Clan.PlayerClan; for a remote player's clan it decided on its own and, e.g., made the clan
        /// join a kingdom (seen in the M2.3 tests). Those decisions belong to the player (R2, R3).
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(TaleWorlds.CampaignSystem.CampaignBehaviors.BarterBehaviors.DiplomaticBartersBehavior), "DailyTickClan")]
        private static bool ClanDiplomacy(Clan clan) => !RemotePlayers.IsRemoteClan(clan);

        // Diagnostics: who stops a remote party besides its player? Finds more single-player assumptions.
        private static int _holdTraces;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MobileParty), nameof(MobileParty.SetMoveModeHold))]
        private static void TraceHold(MobileParty __instance)
        {
            if (_holdTraces >= 10 || !RemotePlayers.IsRemoteParty(__instance)) return;
            string trace = System.Environment.StackTrace;
            if (trace.Contains("HostCommands") || trace.Contains("RemotePlayers") || trace.Contains("RemoteEncounters") || trace.Contains("RemoteMeetings")) return;
            _holdTraces++;
            ModLog.Info($"[Players] {__instance.StringId} stopped by the game:\n{trace}");
        }

        // Diagnostics: where large amounts of a remote player's gold come from or go to.
        private static int _goldTraces;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Hero), nameof(Hero.Gold), MethodType.Setter)]
        private static void TraceGold(Hero __instance, int value)
        {
            if (_goldTraces >= 20 || System.Math.Abs(value - __instance.Gold) < 1000 || !RemotePlayers.IsRemoteHero(__instance) || Trade.HostInventory.Current != null) return;
            _goldTraces++;
            ModLog.Info($"[Players] {__instance.StringId} gold {__instance.Gold} -> {value}:\n{System.Environment.StackTrace}");
        }

        /// <summary>The AI does not go after remote parties, or the host's while it is frozen: it could never reach an encounter with them.</summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(DefaultMobilePartyAIModel), nameof(DefaultMobilePartyAIModel.GetBestInitiativeBehavior))]
        private static void BestInitiative(ref AiBehavior bestInitiativeBehavior, ref MobileParty bestInitiativeTargetParty,
                                           ref float bestInitiativeBehaviorScore)
        {
            if (bestInitiativeBehavior == AiBehavior.EngageParty &&
                (RemotePlayers.IsRemoteParty(bestInitiativeTargetParty) || HostClock.IsHostPartyFrozen(bestInitiativeTargetParty)))
            {
                bestInitiativeBehavior = AiBehavior.None;
                bestInitiativeTargetParty = null;
                bestInitiativeBehaviorScore = 0f;
            }
        }
    }
}

using MbMultiplayer.Diagnostics;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: the party the host themselves has met (R9). In single player the world stands still
    /// while the player talks or decides what to do; in co-op it goes on (HostClock), so the other
    /// party is held, as RemoteMeetings holds the parties remote players meet: it stays where it is and
    /// nobody else starts an encounter with it.
    /// </summary>
    [UsesGameApi]
    internal static class HostEncounter
    {
        private static readonly FieldInfo ConversationParty = GameApi.Field(typeof(ConversationManager), "_conversationParty");

        private static MobileParty _held;
        private static bool _hadNoDecisions;

        /// <summary>The host is talking to this party, or in an encounter with it that is not a battle yet.</summary>
        public static bool IsHeld(MobileParty party) => party != null && party == _held;

        /// <summary>Every frame on the host, before the clock moves the world.</summary>
        public static void Tick(bool worldGoesOn)
        {
            MobileParty met = worldGoesOn ? Met() : null;
            if (met == _held) return;
            Release();
            if (met == null) return;
            _held = met;
            _hadNoDecisions = met.Ai.DoNotMakeNewDecisions;
            if (!_hadNoDecisions) met.Ai.SetDoNotMakeNewDecisions(true);
            met.SetMoveModeHold();
            ModLog.Info($"[Meetings] The host meets {met.StringId} ({met.Name})");
        }

        private static MobileParty Met()
        {
            Campaign campaign = Campaign.Current;
            if (campaign == null) return null;
            MobileParty party = PlayerEncounter.Current != null ? PlayerEncounter.EncounteredMobileParty : null;
            if (party == null && campaign.ConversationManager.IsConversationInProgress)
            {
                party = ConversationParty.GetValue(campaign.ConversationManager) as MobileParty;
            }
            bool canHold = party != null && party.IsActive && !party.IsMainParty && party.MapEvent == null
                           && party.CurrentSettlement == null && party.AttachedTo == null && !RemotePlayers.IsRemoteParty(party);
            return canHold ? party : null;
        }

        public static void Release()
        {
            MobileParty party = _held;
            _held = null;
            if (party == null || !party.IsActive || Campaign.Current == null) return;
            if (!_hadNoDecisions) party.Ai.SetDoNotMakeNewDecisions(false);
            party.Ai.RethinkAtNextHourlyTick = true;
            party.Ai.CheckPartyNeedsUpdate();
            ModLog.Info($"[Meetings] The host and {party.StringId}: meeting over");
        }
    }
}

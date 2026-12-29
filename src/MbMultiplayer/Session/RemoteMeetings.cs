using MbMultiplayer.Core.Commands;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side of peaceful meetings on the map (M2.5b2). In single player the game is paused while
    /// the player talks to a party; in co-op time goes on, so the host holds both parties instead:
    /// the remote player's party and the party met, whose AI makes no new decisions until the
    /// conversation is over. The client talks to the party's leader (ClientEncounters) and may trade
    /// with it (Trade.HostInventory checks the meeting).
    ///
    /// So far caravans and lords (M2.6a) not at war with the player; hostile parties are RemoteBattles,
    /// anyone else is followed but not met.
    /// </summary>
    internal static class RemoteMeetings
    {
        private sealed class Meeting
        {
            public MobileParty Target;
            public bool TargetHadNoDecisions;
            public double Started;
        }

        /// <summary>A forgotten meeting (client crashed mid-conversation) releases the other party.</summary>
        private const double MaxSeconds = 600;

        private static readonly Dictionary<MobileParty, Meeting> Meetings = new Dictionary<MobileParty, Meeting>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        /// <summary>The party a remote party is meeting, or null.</summary>
        public static MobileParty TargetOf(MobileParty party) =>
            party != null && Meetings.TryGetValue(party, out Meeting m) ? m.Target : null;

        public static bool IsHeld(MobileParty party) => HostEncounter.IsHeld(party) || Meetings.Values.Any(m => m.Target == party);

        /// <summary>Why the remote party cannot meet this party, or null.</summary>
        public static string CannotMeet(MobileParty party, MobileParty target)
        {
            if (target == null || !target.IsActive) return "no party";
            if (target.IsMainParty || RemotePlayers.IsRemoteParty(target)) return "another player";
            bool lord = target.IsLordParty && target.LeaderHero != null;
            if (!target.IsCaravan && !lord) return "only caravans and lords can be met so far";
            // The game shows its army menu instead of a conversation there.
            if (lord && (target.Army != null || party.Army != null)) return "in an army";
            if (lord && (target.IsCurrentlyAtSea || party.IsCurrentlyAtSea)) return "at sea";
            if (target.MapEvent != null || target.SiegeEvent != null) return "in a battle";
            if (target.CurrentSettlement != null) return "in a settlement";
            if (FactionManager.IsAtWarAgainstFaction(party.MapFaction, target.MapFaction)) return "hostile";
            if (IsHeld(target) || RemoteBattles.IsHeld(target)) return "already meeting someone";
            return null;
        }

        public static void Start(MobileParty party, MobileParty target)
        {
            var meeting = new Meeting { Target = target, TargetHadNoDecisions = target.Ai.DoNotMakeNewDecisions, Started = Clock.Elapsed.TotalSeconds };
            Meetings[party] = meeting;
            party.SetMoveModeHold();
            if (!meeting.TargetHadNoDecisions) target.Ai.SetDoNotMakeNewDecisions(true);
            target.SetMoveModeHold();
            ModLog.Info($"[Meetings] {party.StringId} meets {target.StringId} ({target.Name})");
            CoopSession.SendToHero(party.LeaderHero, new PartyMeeting { Kind = MeetingKind.Begin, TargetId = target.StringId });
        }

        /// <summary>The meeting is over: the other party goes about its business again.</summary>
        public static void End(MobileParty party, string reason, bool tellClient)
        {
            if (party == null || !Meetings.TryGetValue(party, out Meeting meeting)) return;
            Meetings.Remove(party);
            MobileParty target = meeting.Target;
            if (target.IsActive)
            {
                if (!meeting.TargetHadNoDecisions) target.Ai.SetDoNotMakeNewDecisions(false);
                target.Ai.RethinkAtNextHourlyTick = true;
                target.Ai.CheckPartyNeedsUpdate();
            }
            ModLog.Info($"[Meetings] {party.StringId} and {target.StringId}: meeting over ({reason})");
            if (tellClient && party.LeaderHero != null)
            {
                CoopSession.SendToHero(party.LeaderHero, new PartyMeeting { Kind = MeetingKind.End, TargetId = target.StringId });
            }
        }

        /// <summary>The player's End: their conversation is over.</summary>
        public static void OnCommand(MobileParty party, PartyMeeting command)
        {
            MobileParty target = TargetOf(party);
            if (command.Kind == MeetingKind.End && target != null && target.StringId == command.TargetId) End(party, "the player left", tellClient: false);
        }

        public static void Tick()
        {
            if (Meetings.Count == 0) return;
            double now = Clock.Elapsed.TotalSeconds;
            foreach (KeyValuePair<MobileParty, Meeting> pair in Meetings.ToList())
            {
                MobileParty party = pair.Key, target = pair.Value.Target;
                string reason = !party.IsActive || !RemotePlayers.IsRemoteParty(party) ? "the player's party is gone"
                    : !target.IsActive ? "the other party is gone"
                    : party.MapEvent != null || target.MapEvent != null ? "a battle"
                    : now - pair.Value.Started > MaxSeconds ? "timed out"
                    : null;
                if (reason != null) End(party, reason, tellClient: true);
            }
        }

        public static void Clear()
        {
            if (Campaign.Current != null)
            {
                foreach (MobileParty party in Meetings.Keys.ToList()) End(party, "the session ended", tellClient: false);
            }
            Meetings.Clear();
        }
    }
}

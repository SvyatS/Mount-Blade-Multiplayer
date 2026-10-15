using System.Collections.Generic;
using System.Diagnostics;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: the parties of remote players. Like the host's own main party, they run the party
    /// movement AI (which follows the given order) but never make decisions of their own; their
    /// orders come only from their players (M2.3).
    ///
    /// Until encounters with remote players exist, these parties take part in no encounter at all
    /// (RemotePartyPatches): they do not enter settlements and nobody fights them.
    ///
    /// Harmony patches ask <see cref="IsRemote"/> for every party every tick, so it is a set lookup;
    /// the set is rebuilt when the registry changes and once a second (a hero can change parties).
    /// </summary>
    internal static class PlayerParties
    {
        private static readonly HashSet<MobileParty> Remote = new HashSet<MobileParty>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double _nextRefresh;

        /// <summary>True on the host for a party led by a remote player's hero.</summary>
        public static bool IsRemote(MobileParty party) =>
            party != null && Remote.Count > 0 && CoopSession.Role == CoopRole.Host && Remote.Contains(party);

        public static bool IsRemote(PartyBase party) => party != null && party.IsMobile && IsRemote(party.MobileParty);

        private static readonly HashSet<Clan> RemoteClans = new HashSet<Clan>();

        /// <summary>True on the host for a clan led by a remote player: its decisions are the player's, not the AI's.</summary>
        public static bool IsRemoteClan(Clan clan) =>
            clan != null && RemoteClans.Count > 0 && CoopSession.Role == CoopRole.Host && RemoteClans.Contains(clan);

        public static void Tick()
        {
            if (Clock.Elapsed.TotalSeconds >= _nextRefresh) Refresh();
            if (Clock.Elapsed.TotalSeconds >= _nextLog) LogState();
        }

        private static double _nextLog;

        /// <summary>Diagnostics: where remote parties are and what they are doing.</summary>
        private static void LogState()
        {
            _nextLog = Clock.Elapsed.TotalSeconds + 30.0;
            if (Remote.Count == 0) return;
            ModLog.Info($"[Players] host time mode {Campaign.Current.TimeControlMode}, AI ticks run by the mod {Patches.HostAiTickPatches.ExtraThinks}");
            foreach (MobileParty p in Remote)
            {
                ModLog.Info($"[Players] {p.StringId}: at {p.Position.X:F2},{p.Position.Y:F2}, {p.DefaultBehavior}/{p.ShortTermBehavior}, " +
                            $"navigation {p.PartyMoveMode}, ai {(p.Ai.IsDisabled ? "off" : "on")}{(p.Ai.DoNotMakeNewDecisions ? " no-decisions" : "")}, " +
                            $"settlement {p.CurrentSettlement?.StringId ?? "-"}, event {(p.MapEvent != null ? "yes" : "-")}");
            }
        }

        public static void Refresh()
        {
            _nextRefresh = Clock.Elapsed.TotalSeconds + 1.0;
            Remote.Clear();
            RemoteClans.Clear();
            CoopPlayersBehavior players = CoopPlayersBehavior.Current;
            if (players == null) return;
            foreach (Hero hero in players.RemotePlayerHeroes())
            {
                MobileParty party = hero.PartyBelongedTo;
                if (party != null && party.LeaderHero == hero) Remote.Add(party);
                if (hero.Clan != null && hero.Clan.Leader == hero) RemoteClans.Add(hero.Clan);
            }
        }

        public static void Clear()
        {
            Remote.Clear();
            RemoteClans.Clear();
        }

        /// <summary>
        /// Puts a remote player's party under player control: movement AI on, decisions off, and
        /// standing still until its player gives an order. Saved with the world.
        /// </summary>
        public static void TakeControl(MobileParty party)
        {
            if (party.Ai.IsDisabled) party.Ai.EnableAi(); // M1.4 parties were created with the AI disabled
            if (!party.Ai.DoNotMakeNewDecisions) party.Ai.SetDoNotMakeNewDecisions(true);
            party.SetMoveModeHold();
        }

        /// <summary>The player left: the party stops where it is.</summary>
        public static void OnPlayerLeft(string heroId)
        {
            MobileParty party = CoopPlayersBehavior.FindHeroById(heroId)?.PartyBelongedTo;
            if (party != null && party.LeaderHero?.StringId == heroId && party.MapEvent == null)
            {
                party.SetMoveModeHold();
            }
        }
    }
}

using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: what belongs to remote players — their heroes, the clans they lead and the parties
    /// they lead. The game tells "the player" apart only by comparing with Hero.MainHero,
    /// Clan.PlayerClan and MobileParty.MainParty (D12); these sets are the co-op counterpart, used by
    /// the patches that keep the AI from deciding for remote players (PlayerContext).
    ///
    /// Remote parties, like the host's own main party, run the party movement AI (which follows the
    /// given order) but never make decisions of their own; their orders come only from their players
    /// (M2.3). Until encounters with remote players exist, they take part in no encounter at all
    /// (RemotePartyPatches): they do not enter settlements and nobody fights them.
    ///
    /// Harmony patches ask these for every party every tick, so they are set lookups; the sets are
    /// rebuilt when the registry changes and once a second (a hero can change parties or clans).
    /// </summary>
    internal static class RemotePlayers
    {
        private static readonly HashSet<MobileParty> Remote = new HashSet<MobileParty>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double _nextRefresh;

        private static bool Active => CoopSession.Role == CoopRole.Host;

        /// <summary>True on the host for a party led by a remote player's hero.</summary>
        public static bool IsRemoteParty(MobileParty party) =>
            party != null && Remote.Count > 0 && Active && Remote.Contains(party);

        public static bool IsRemoteParty(PartyBase party) => party != null && party.IsMobile && IsRemoteParty(party.MobileParty);

        private static readonly HashSet<Clan> RemoteClans = new HashSet<Clan>();

        /// <summary>True on the host for a clan led by a remote player: its decisions are the player's, not the AI's.</summary>
        public static bool IsRemoteClan(Clan clan) =>
            clan != null && RemoteClans.Count > 0 && Active && RemoteClans.Contains(clan);

        private static readonly HashSet<Hero> RemoteHeroes = new HashSet<Hero>();

        /// <summary>True on the host for a remote player's own hero (the counterpart of Hero.MainHero).</summary>
        public static bool IsRemoteHero(Hero hero) =>
            hero != null && RemoteHeroes.Count > 0 && Active && RemoteHeroes.Contains(hero);

        /// <summary>The remote player whose clan this is (its leader), or null.</summary>
        public static Hero PlayerOfClan(Clan clan) => IsRemoteClan(clan) ? clan.Leader : null;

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
            ModLog.Info($"[Players] host time mode {Campaign.Current.TimeControlMode}, AI ticks run by the mod {Patches.HostAiTickPatches.ExtraThinks} (decisions {Patches.HostAiTickPatches.ExtraDecisions}); guards: {Patches.SinglePlayerGuards.Describe()}");
            foreach (MobileParty p in Remote)
            {
                ModLog.Info($"[Players] {p.StringId}: at {p.Position.X:F2},{p.Position.Y:F2}, {p.DefaultBehavior}/{p.ShortTermBehavior}, " +
                            $"navigation {p.PartyMoveMode}, ai {(p.Ai.IsDisabled ? "off" : "on")}{(p.Ai.DoNotMakeNewDecisions ? " no-decisions" : "")}, " +
                            $"settlement {p.CurrentSettlement?.StringId ?? "-"}, event {(p.MapEvent != null ? "yes" : "-")}");
                if (p.Army == null) continue;
                // Diagnostics (M2.1b): what the members of a player's army are doing.
                ModLog.Info($"[Players] {p.StringId}: army {p.Army.Name} led by {p.Army.LeaderParty?.StringId}, cohesion {p.Army.Cohesion:F1}, " +
                            $"attached [{string.Join(", ", p.Army.LeaderParty?.AttachedParties.Select(a => a.StringId) ?? Enumerable.Empty<string>())}]");
                foreach (MobileParty m in p.Army.Parties)
                {
                    if (m == p.Army.LeaderParty) continue;
                    ModLog.Info($"[Players]   member {m.StringId}: {m.DefaultBehavior}/{m.ShortTermBehavior} -> {m.TargetParty?.StringId ?? m.TargetSettlement?.StringId ?? "-"}, " +
                                $"short-term target {m.ShortTermTargetParty?.StringId ?? "-"}, in {m.CurrentSettlement?.StringId ?? "-"}, " +
                                $"{System.Math.Sqrt(m.Position.DistanceSquared(p.Army.LeaderParty.Position)):F2} from the leader, attached to {m.AttachedTo?.StringId ?? "-"}, " +
                                $"ai {(m.Ai.IsDisabled ? "off" : "on")}{(m.Ai.DoNotMakeNewDecisions ? " no-decisions" : "")}, event {(m.MapEvent != null ? "yes" : "-")}");
                }
            }
        }

        public static void Refresh()
        {
            _nextRefresh = Clock.Elapsed.TotalSeconds + 1.0;
            Remote.Clear();
            RemoteClans.Clear();
            RemoteHeroes.Clear();
            CoopPlayersBehavior players = CoopPlayersBehavior.Current;
            if (players == null) return;
            foreach (Hero hero in players.RemotePlayerHeroes())
            {
                if (!hero.IsAlive) continue;
                RemoteHeroes.Add(hero);
                MobileParty party = hero.PartyBelongedTo;
                if (party != null && party.LeaderHero == hero) Remote.Add(party);
                if (hero.Clan != null && hero.Clan.Leader == hero) RemoteClans.Add(hero.Clan);
            }
        }

        public static void Clear()
        {
            Remote.Clear();
            RemoteClans.Clear();
            RemoteHeroes.Clear();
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
            RemoteBattles.OnBusy(CoopPlayersBehavior.FindHeroById(heroId), busy: false);
            MobileParty party = CoopPlayersBehavior.FindHeroById(heroId)?.PartyBelongedTo;
            if (party != null && party.LeaderHero?.StringId == heroId) RemoteMeetings.End(party, "the player left", tellClient: false);
            if (party != null && party.LeaderHero?.StringId == heroId && party.MapEvent == null)
            {
                party.SetMoveModeHold();
            }
        }
    }
}

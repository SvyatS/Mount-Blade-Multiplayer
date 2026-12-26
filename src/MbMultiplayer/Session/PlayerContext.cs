using MbMultiplayer.Diagnostics;
using HarmonyLib;
using System;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: runs game code "as" a remote player. The game knows only one player: Hero.MainHero
    /// (Game.PlayerTroop), Clan.PlayerClan (Campaign.PlayerDefaultFaction) and MobileParty.MainParty
    /// (Campaign.MainParty), all plain properties. For the duration of a call these are switched to
    /// the remote player's hero, clan and party, so every single-player check in that call treats the
    /// remote player as the player — exactly what the game does for the local player.
    ///
    /// Only the remote player's own hero, clan and party change sides: AI clans in that player's
    /// kingdom, and AI kingdoms, stay AI.
    ///
    /// Must be used on the main thread, outside the map screen's asynchronous AI task (which runs
    /// between frames and is awaited at the start of every campaign tick).
    /// </summary>
    [UsesGameApi]
    internal static class PlayerContext
    {
        private static readonly Action<Campaign, Clan> SetPlayerClan =
            GameApi.Delegate<Action<Campaign, Clan>>(GameApi.Setter(typeof(Campaign), "PlayerDefaultFaction"));
        private static readonly Action<Campaign, MobileParty> SetMainParty =
            GameApi.Delegate<Action<Campaign, MobileParty>>(GameApi.Setter(typeof(Campaign), nameof(Campaign.MainParty)));

        /// <summary>The remote player the game currently runs as, or null (the local player).</summary>
        public static Hero Current { get; private set; }

        public static bool IsSwitched => Current != null;

        private static int _mainThreadId = -1;

        /// <summary>
        /// Called every application tick (the thread the campaign ticks on). Not at module load: the
        /// game loads modules on another thread (seen 2026-10-16, every switch was refused).
        /// </summary>
        public static void CaptureMainThread()
        {
            if (_mainThreadId >= 0) return;
            _mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
            ModLog.Info($"[Context] Main thread: {_mainThreadId}");
        }

        /// <summary>
        /// "The player" is process-wide state: switching it from a worker thread (the map screen's
        /// asynchronous AI task) would change it under the main thread's feet.
        /// </summary>
        public static bool OnMainThread => System.Threading.Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        /// <summary>What the local player was before the outermost switch (for <see cref="Suspend"/>).</summary>
        private static Scope _local;

        public sealed class Scope
        {
            internal Hero Hero;
            internal BasicCharacterObject Troop;
            internal Clan Clan;
            internal MobileParty Party;
        }

        /// <summary>Switches "the player" to <paramref name="player"/>; returns what to restore, or null if nothing changed.</summary>
        public static Scope Enter(Hero player)
        {
            if (player == null || player == Current || player.Clan == null) return null;
            Campaign campaign = Campaign.Current;
            var scope = new Scope
            {
                Hero = Current,
                Troop = Game.Current.PlayerTroop,
                Clan = Clan.PlayerClan,
                Party = campaign.MainParty,
            };
            if (Current == null) _local = scope;
            Game.Current.PlayerTroop = player.CharacterObject;
            SetPlayerClan(campaign, player.Clan);
            // A player without a party of their own keeps the host's main party: game code assumes there is one.
            MobileParty party = player.PartyBelongedTo;
            if (party != null && party.LeaderHero == player) SetMainParty(campaign, party);
            Current = player;
            return scope;
        }

        /// <summary>
        /// Inside a switch: makes the local player "the player" again for code that must not run as
        /// the remote player (e.g. game logic that updates the local map screen); returns what to
        /// restore with <see cref="Exit"/>, or null if nothing is switched.
        /// </summary>
        public static Scope Suspend()
        {
            if (Current == null || _local == null) return null;
            Campaign campaign = Campaign.Current;
            var scope = new Scope
            {
                Hero = Current,
                Troop = Game.Current.PlayerTroop,
                Clan = Clan.PlayerClan,
                Party = campaign.MainParty,
            };
            Game.Current.PlayerTroop = _local.Troop;
            SetPlayerClan(campaign, _local.Clan);
            SetMainParty(campaign, _local.Party);
            Current = null;
            return scope;
        }

        public static void Exit(Scope scope)
        {
            if (scope == null) return;
            Campaign campaign = Campaign.Current;
            Game.Current.PlayerTroop = scope.Troop;
            SetPlayerClan(campaign, scope.Clan);
            SetMainParty(campaign, scope.Party);
            Current = scope.Hero;
        }
    }
}

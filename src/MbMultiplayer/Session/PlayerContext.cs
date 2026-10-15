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
    internal static class PlayerContext
    {
        private static readonly Action<Campaign, Clan> SetPlayerClan =
            AccessTools.MethodDelegate<Action<Campaign, Clan>>(AccessTools.PropertySetter(typeof(Campaign), "PlayerDefaultFaction"));
        private static readonly Action<Campaign, MobileParty> SetMainParty =
            AccessTools.MethodDelegate<Action<Campaign, MobileParty>>(AccessTools.PropertySetter(typeof(Campaign), nameof(Campaign.MainParty)));

        /// <summary>The remote player the game currently runs as, or null (the local player).</summary>
        public static Hero Current { get; private set; }

        public static bool IsSwitched => Current != null;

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
            Game.Current.PlayerTroop = player.CharacterObject;
            SetPlayerClan(campaign, player.Clan);
            // A player without a party of their own keeps the host's main party: game code assumes there is one.
            MobileParty party = player.PartyBelongedTo;
            if (party != null && party.LeaderHero == player) SetMainParty(campaign, party);
            Current = player;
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

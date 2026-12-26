using MbMultiplayer.Diagnostics;
using System;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Client side: makes the player's own hero the local main hero in the host's world.
    ///
    /// The game derives "the player" from Hero.MainHero (Game.PlayerTroop), Clan.PlayerClan
    /// (Campaign.PlayerDefaultFaction) and MobileParty.MainParty (Campaign.MainParty).
    ///
    /// This must run right after the save is deserialized (OnGameLoaded), before the map screen and
    /// the saved game menu are set up: switching later, with the map screen built around the host's
    /// party (e.g. inside a village menu), crashes the engine natively (0xC0000005).
    /// ChangePlayerCharacterAction is not usable either: it is meant for heirs and hands the old main
    /// party over to the new hero.
    /// </summary>
    [UsesGameApi]
    internal static class PlayerBinding
    {
        // Set by name below: here only for the start-up check.
        private static readonly object[] Checked =
        {
            GameApi.Property(typeof(Campaign), "PlayerEncounter"), GameApi.Property(typeof(Campaign), "LocationEncounter"),
            GameApi.Property(typeof(Campaign), "PlayerDefaultFaction"), GameApi.Property(typeof(Campaign), "MainParty"),
            GameApi.Field(typeof(TaleWorlds.CampaignSystem.GameState.MapStateData), "GameMenuId"),
        };

        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static bool BindOnLoad(string heroId, out string error)
        {
            error = null;
            Hero hero = CoopPlayersBehavior.FindHeroById(heroId);
            if (hero == null)
            {
                error = $"hero '{heroId}' not found in the world";
                return false;
            }
            MobileParty party = RemoteCaptivity.PartyOf(hero); // waiting for its leader while the hero is a prisoner
            if (hero.Clan == null || party == null)
            {
                error = $"hero '{heroId}' has no clan or party";
                return false;
            }

            try
            {
                Campaign campaign = Campaign.Current;
                Hero previous = Hero.MainHero;

                // The world was saved with the host's local interaction state (encounter, open menu);
                // it belongs to the host's party, not to ours.
                SetProperty(campaign, "PlayerEncounter", null);
                SetProperty(campaign, "LocationEncounter", null);
                SetProperty(campaign.MapStateData, "GameMenuId", null);

                Game.Current.PlayerTroop = hero.CharacterObject;
                SetProperty(campaign, "PlayerDefaultFaction", hero.Clan);
                SetProperty(campaign, "MainParty", party);

                ModLog.Info($"[Binding] Main hero {previous?.StringId} -> {Hero.MainHero?.StringId} ({Hero.MainHero?.Name}), " +
                            $"clan {Clan.PlayerClan?.StringId}, main party {MobileParty.MainParty?.StringId}");
                return IsBoundTo(heroId);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                ModLog.Error("[Binding] Failed", ex);
                return false;
            }
        }

        public static bool IsBoundTo(string heroId) =>
            Hero.MainHero?.StringId == heroId
            && Clan.PlayerClan == Hero.MainHero.Clan
            && MobileParty.MainParty != null
            && MobileParty.MainParty == RemoteCaptivity.PartyOf(Hero.MainHero);

        /// <summary>
        /// Sets a property or field (the game mixes both for this state). Walks base types: a private
        /// setter of a base class (e.g. Campaign.MainParty on a CampaignStoryMode instance) is not
        /// visible through the derived type.
        /// </summary>
        private static void SetProperty(object target, string name, object value)
        {
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                PropertyInfo property = type.GetProperty(name, Instance | BindingFlags.DeclaredOnly);
                MethodInfo setter = property?.GetSetMethod(nonPublic: true);
                if (setter != null)
                {
                    setter.Invoke(target, new[] { value });
                    return;
                }
                FieldInfo field = type.GetField(name, Instance | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    field.SetValue(target, value);
                    return;
                }
            }
            throw new MissingMemberException(target.GetType().Name, name);
        }
    }
}

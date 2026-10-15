using Helpers;
using MbMultiplayer.Core.Protocol;
using System;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Localization;
using TaleWorlds.ObjectSystem;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: puts a new player into the world as the leader of a new clan with their own party,
    /// near a town of the chosen culture. Must run on the main thread with the campaign map active.
    /// </summary>
    internal static class PlayerHeroFactory
    {
        public const int StartingGold = 1000;

        /// <summary>Main cultures with lord templates in v1.4.8 (Nords need War Sails).</summary>
        public static readonly string[] Cultures = { "empire", "aserai", "sturgia", "vlandia", "battania", "khuzait" };

        public static Hero Create(CharacterSpec spec, out string error)
        {
            error = null;
            var culture = MBObjectManager.Instance.GetObject<CultureObject>(spec.CultureId);
            if (culture == null || !culture.IsMainCulture)
            {
                error = $"unknown culture '{spec.CultureId}'";
                return null;
            }

            CharacterObject template = culture.LordTemplates.FirstOrDefault(t => t.IsFemale == spec.IsFemale)
                                       ?? culture.LordTemplates.FirstOrDefault();
            if (template == null)
            {
                error = $"culture '{spec.CultureId}' has no lord templates";
                return null;
            }

            var towns = Settlement.All.Where(s => s.IsTown && s.Culture == culture).ToList();
            Settlement home = towns.Count > 0 ? towns[MBRandom.RandomInt(towns.Count)] : Settlement.All.First(s => s.IsTown);

            // Same steps the game uses for a new clan (Clan.CreateCompanionToLordClan), without a fief or kingdom.
            Clan clan = Clan.CreateClan("mbmp_player_clan");
            var clanName = new TextObject(spec.ClanName);
            clan.ChangeClanName(clanName, clanName);
            clan.Culture = culture;
            clan.Banner = Banner.CreateRandomClanBanner();
            clan.SetInitialHomeSettlement(home);
            clan.IsNoble = true;

            Hero hero = HeroCreator.CreateSpecialHero(template, home, clan, null, spec.Age);
            var name = new TextObject(spec.Name);
            hero.SetName(name, name);
            hero.SetNewOccupation(Occupation.Lord);
            hero.ChangeState(Hero.CharacterStates.Active);
            clan.SetLeader(hero);
            CampaignEventDispatcher.Instance.OnClanCreated(clan, isCompanion: false);

            MobileParty party = MobilePartyHelper.SpawnLordParty(hero, home);
            KeepOnlyLeader(party, hero);
            PlayerParties.TakeControl(party);
            GiveGoldAction.ApplyBetweenCharacters(null, hero, StartingGold, disableNotification: true);

            ModLog.Info($"[Players] Created {hero.StringId} '{hero.Name}' of {culture.StringId}, clan {clan.StringId} '{clan.Name}', " +
                        $"party {party.StringId} at {home.Name}");
            return hero;
        }

        /// <summary>A new player starts like in single player: alone, recruiting their own troops.</summary>
        private static void KeepOnlyLeader(MobileParty party, Hero hero)
        {
            foreach (TroopRosterElement element in party.MemberRoster.GetTroopRoster().ToList())
            {
                if (element.Character != hero.CharacterObject)
                {
                    party.MemberRoster.AddToCounts(element.Character, -element.Number);
                }
            }
        }
    }
}

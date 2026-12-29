using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Screens;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.ViewModelCollection.CharacterDeveloper;
using TaleWorlds.Core;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// The party screen, the character screen and a talk with a lord of a remote player (M2.6a–c):
    ///   MBMP_DEV_SCREENS=1 (host): gives the player soldiers ready for an upgrade, prisoners ready to
    ///     join, gold, a skill level with a perk, attribute and focus points; once the points are used,
    ///     brings a peaceful lord next to the player.
    ///   MBMP_CLIENT_SCREENS=1 (client): in the party screen upgrades, recruits, dismisses and releases,
    ///     first cancelled, then with Done; in the character screen chooses a perk, an attribute and a
    ///     focus point; then meets the lord, talks and leaves. Results: "[Dev] Screens CHECK".
    /// </summary>
    internal static class DevScreensScenario
    {
        private static readonly bool HostSide = Environment.GetEnvironmentVariable("MBMP_DEV_SCREENS") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_SCREENS") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Screens");

        private static bool _prepared;
        private static int _step;
        private static double _start = -1, _at;

        private static string _membersBefore, _prisonersBefore, _membersWanted, _prisonersWanted;
        private static int _gold;
        private static PerkObject _perk;
        private static CharacterAttribute _attribute;
        private static SkillObject _skill;
        private static int _attributeWanted, _focusWanted;

        public static void Tick()
        {
            if (Campaign.Current == null) return;
            if (HostSide && !_prepared && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0) Prepare();
            if (_prepared && !_lordBrought && CoopSession.PlayersInGame > 0) BringLord();
            if (!Enabled || !CoopSession.IsClientInGame || MobileParty.MainParty == null) return;
            double t = Clock.Elapsed.TotalSeconds;
            if (_start < 0) _start = _at = t;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Screens: step {_step} failed", ex);
                Checks.Check("no errors", false, ex.Message);
                _step = 99;
            }
            if (_step == 99) Checks.Finish();
        }

        private static CharacterObject PrisonerTroop => CharacterObject.All.First(c => c.StringId == "looter");

        private static void Prepare()
        {
            _prepared = true;
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            CharacterObject troop = hero.Culture.BasicTroop, prisoner = PrisonerTroop;
            party.MemberRoster.AddToCounts(troop, 6);
            party.MemberRoster.AddXpToTroop(troop, troop.GetUpgradeXpCost(party.Party, 0) * 3);
            party.PrisonRoster.AddToCounts(prisoner, 5);
            party.PrisonRoster.AddXpToTroop(prisoner, prisoner.ConformityNeededToRecruitPrisoner * 3);
            GiveGoldAction.ApplyBetweenCharacters(null, hero, 3000, disableNotification: true);
            // Lords hire only clans of some renown.
            int tier = Campaign.Current.Models.ClanTierModel.MercenaryEligibleTier;
            hero.Clan.AddRenown(Math.Max(0, Campaign.Current.Models.ClanTierModel.GetRequiredRenownForTier(tier) - hero.Clan.Renown) + 1, shouldNotify: false);
            // A new player is made from a lord template, and the game has chosen the perks for its skills:
            // raise a skill to the first perk that is still open.
            PerkObject open = PerkObject.All.Where(p => p.Skill == DefaultSkills.Scouting && !hero.GetPerkValue(p)
                                                        && (p.AlternativePerk == null || !hero.GetPerkValue(p.AlternativePerk)))
                .OrderBy(p => p.RequiredSkillValue).First();
            hero.HeroDeveloper.SetInitialSkillLevel(DefaultSkills.Scouting, Math.Max(hero.GetSkillValue(DefaultSkills.Scouting), (int)open.RequiredSkillValue));
            hero.HeroDeveloper.UnspentAttributePoints += 1;
            hero.HeroDeveloper.UnspentFocusPoints += 1;
            _focusGiven = hero.HeroDeveloper.UnspentFocusPoints;
            CoopSession.Touch(new object[] { hero, hero.Clan, hero.HeroDeveloper, party, party.Party, party.MemberRoster, party.PrisonRoster });
            ModLog.Info($"[Dev] Screens: {party.StringId} prepared: {Describe(party.MemberRoster)}; prisoners {Describe(party.PrisonRoster)}; " +
                        $"Scouting {hero.GetSkillValue(DefaultSkills.Scouting)} for {open.StringId}, {hero.HeroDeveloper.UnspentAttributePoints} attribute and {_focusGiven} focus points");
        }

        private static bool _lordBrought;
        private static int _focusGiven;

        private static void BringLord()
        {
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            if (hero.HeroDeveloper.UnspentFocusPoints >= _focusGiven) return;
            _lordBrought = true;
            MobileParty lord = MobileParty.All.Where(p => p != party && RemoteMeetings.CannotMeet(party, p) == null && p.IsLordParty)
                .OrderBy(p => p.Position.DistanceSquared(party.Position))
                .First(p => Conversations.CannotSay(hero, p.LeaderHero, p, "mercenary_player_accepts_lord_answer") == null);
            lord.Position = NavigationHelper.FindReachablePointAroundPosition(party.Position, MobileParty.NavigationType.Default, 3f, 2f);
            lord.Ai.SetDoNotMakeNewDecisions(true);
            lord.SetMoveModeHold();
            ModLog.Info($"[Dev] Screens: {lord.StringId} ({lord.Name}) brought to the player");
        }

        // ------------------------------------------------------------ talking to a lord

        private static MobileParty _lord;
        private static double _nextLine;
        private static readonly List<string> Said = new List<string>();

        /// <summary>Small talk, a mercenary contract signed and ended, goodbye. The introduction before it varies.</summary>
        private static readonly string[] Script =
        {
            "main_option_discussions_3", "hero_special_request",
            "main_option_discussions_3", "player_want_to_join_faction_as_mercenary_or_vassal", "player_is_offering_mercenary",
            "mercenary_player_accepts", "player_joined_2",
            "main_option_discussions_3", "player_want_to_end_mercenary_service", "lord_ask_exit_service_confirm",
            "player_is_leaving_neutral_or_friendly",
        };

        private static int _line;
        private static Kingdom _kingdom;

        /// <summary>Says the next line of the script as soon as it can be chosen.</summary>
        private static void Talk(double t)
        {
            ConversationManager conversation = Campaign.Current.ConversationManager;
            if (!conversation.IsConversationInProgress || t < _nextLine) return;
            _nextLine = t + 1;
            List<ConversationSentenceOption> options = conversation.CurOptions;
            if (options.Count == 0)
            {
                conversation.ContinueConversation();
                return;
            }
            Clan clan = Clan.PlayerClan;
            string line = Script[_line];
            if (options.Any(o => o.Id == line && o.IsClickable))
            {
                if (line == "main_option_discussions_3" && Said.Contains("player_joined_2"))
                {
                    Checks.Check("hired as a mercenary", clan.IsUnderMercenaryService && clan.Kingdom == _kingdom && _kingdom != null,
                                 $"{clan.Kingdom?.StringId ?? "-"}, wanted {_kingdom?.StringId ?? "-"}; {Conversations.LastResult}");
                }
                if (line == "player_is_leaving_neutral_or_friendly")
                {
                    Checks.Check("contract ended", !clan.IsUnderMercenaryService && clan.Kingdom == null, $"{clan.Kingdom?.StringId ?? "-"}; {Conversations.LastResult}");
                }
                _line++;
            }
            else if (_line == 0 && options.Any(o => o.IsClickable))
            {
                line = options.First(o => o.IsClickable).Id; // introducing oneself
            }
            else
            {
                return; // step 8 gives up after a minute
            }
            ModLog.Info($"[Dev] Screens: say {line} (options {string.Join(", ", options.Select(o => o.Id + (o.IsClickable ? "" : "(off)")))})");
            Said.Add(line);
            conversation.DoOption(line);
        }

        private static void Step(double t)
        {
            MobileParty party = MobileParty.MainParty;
            Hero hero = Hero.MainHero;
            switch (_step)
            {
                case 0 when t >= _at + 8 && party.PrisonRoster.GetTroopCount(PrisonerTroop) >= 5 && party.MemberRoster.GetTroopCount(hero.Culture.BasicTroop) >= 6:
                {
                    Remember(party, hero);
                    PartyScreenLogic logic = Open();
                    MakeMoves(logic, hero);
                    PartyScreenHelper.GetActivePartyState().PartyScreenLogic.Reset(fromCancel: true);
                    PartyScreenHelper.CloseScreen(isForced: false, fromCancel: true);
                    Checks.Check("cancel: nothing changed or sent", Unchanged(party) && ClientPartyScreen.LastResult == null, Describe(party.MemberRoster));
                    Next(t);
                    break;
                }
                case 0 when t >= _at + 60:
                    Fail("soldiers and prisoners from the host", $"{Describe(party.MemberRoster)}; prisoners {Describe(party.PrisonRoster)}");
                    break;

                case 1 when t >= _at + 3:
                {
                    Remember(party, hero);
                    PartyScreenLogic logic = Open();
                    MakeMoves(logic, hero);
                    logic.RemoveZeroCounts();
                    _membersWanted = Describe(logic.MemberRosters[1]);
                    _prisonersWanted = Describe(logic.PrisonerRosters[1]);
                    Checks.Check("the screen shows the moves", _membersWanted != _membersBefore && _prisonersWanted != _prisonersBefore, $"{_membersWanted}; prisoners {_prisonersWanted}");
                    PartyScreenHelper.CloseScreen(isForced: false);
                    Checks.Check("done: the client's own world waits for the host", Unchanged(party), Describe(party.MemberRoster));
                    Next(t);
                    break;
                }
                case 2 when ClientPartyScreen.LastResult != null && (Describe(party.MemberRoster) == _membersWanted && hero.Gold != _gold || t >= _at + 15):
                {
                    CommandResult result = ClientPartyScreen.LastResult;
                    Checks.Check("the host made the moves", result.Applied && result.Error == "", result.ToString());
                    Checks.Check("soldiers as in the screen", Describe(party.MemberRoster) == _membersWanted, $"{Describe(party.MemberRoster)} vs {_membersWanted}");
                    Checks.Check("prisoners as in the screen", Describe(party.PrisonRoster) == _prisonersWanted, $"{Describe(party.PrisonRoster)} vs {_prisonersWanted}");
                    Checks.Check("upgrades paid", result.Total > 0 && hero.Gold == _gold - result.Total, $"{_gold} -> {hero.Gold}, cost {result.Total}");
                    Next(t);
                    break;
                }
                case 2 when t >= _at + 20:
                    Fail("the host made the moves", "no answer in 20 s");
                    break;

                case 3 when t >= _at + 2:
                    Develop(hero);
                    Next(t);
                    break;
                case 4 when ClientDevelopment.LastResult != null && (hero.GetPerkValue(_perk) || t >= _at + 15):
                    Checks.Check("the host developed the hero", ClientDevelopment.LastResult.Applied, ClientDevelopment.LastResult.ToString());
                    Next(t);
                    break;
                case 4 when t >= _at + 20:
                    Fail("the host developed the hero", "no answer in 20 s");
                    break;
                case 5 when t >= _at + 4:
                    Checks.Check("perk", hero.GetPerkValue(_perk), _perk.StringId);
                    Checks.Check("attribute", hero.GetAttributeValue(_attribute) == _attributeWanted, $"{_attribute.StringId} {hero.GetAttributeValue(_attribute)}, wanted {_attributeWanted}");
                    Checks.Check("focus", hero.HeroDeveloper.GetFocus(_skill) == _focusWanted, $"{_skill.StringId} {hero.HeroDeveloper.GetFocus(_skill)}, wanted {_focusWanted}");
                    Next(t);
                    break;

                case 6 when t >= _at + 6:
                    _lord = MobileParty.All.Where(p => p != party && p.IsActive && p.IsLordParty && p.LeaderHero != null && p.Army == null && p.MapEvent == null
                                                       && p.CurrentSettlement == null && !FactionManager.IsAtWarAgainstFaction(p.MapFaction, party.MapFaction))
                        .OrderBy(p => p.Position.DistanceSquared(party.Position)).First();
                    ModLog.Info($"[Dev] Screens: go to {_lord.StringId} ({_lord.Name}), {_lord.Position.Distance(party.Position):F1} away");
                    party.SetMoveEngageParty(_lord, MobileParty.NavigationType.Default);
                    Next(t);
                    break;
                case 7 when ClientEncounters.Meeting != null && Campaign.Current.ConversationManager.IsConversationInProgress:
                    Checks.Check("met the lord", ClientEncounters.Meeting.IsLordParty, $"{ClientEncounters.Meeting.StringId}, wanted {_lord.StringId}");
                    _lord = ClientEncounters.Meeting;
                    _kingdom = _lord.LeaderHero?.Clan?.Kingdom;
                    Next(t);
                    break;
                case 7 when t >= _at + 60:
                    Fail("met the lord", $"no meeting in 60 s, {_lord.Position.Distance(party.Position):F1} away");
                    break;
                case 8 when ClientEncounters.Meeting != null && t < _at + 60:
                    Talk(t);
                    break;
                case 8:
                    Checks.Check("left the conversation", ClientEncounters.Meeting == null && Said.Contains("player_is_leaving_neutral_or_friendly"), string.Join(", ", Said));
                    Next(t);
                    break;
                case 9 when t >= _at + 8: // long enough for the desync check to go round
                    Checks.Check("the lord is an acquaintance", _lord.LeaderHero != null && _lord.LeaderHero.HasMet, _lord.StringId);
                    Checks.Check("back on the map", Campaign.Current.CurrentMenuContext == null && TaleWorlds.CampaignSystem.Encounters.PlayerEncounter.Current == null, "no menu, no encounter");
                    _step = 99;
                    break;
            }
        }

        private static PartyScreenLogic Open()
        {
            PartyScreenHelper.OpenScreenAsNormal();
            return PartyScreenHelper.GetActivePartyState().PartyScreenLogic;
        }

        private static void MakeMoves(PartyScreenLogic logic, Hero hero)
        {
            const PartyScreenLogic.PartyRosterSide own = PartyScreenLogic.PartyRosterSide.Right;
            CharacterObject troop = hero.Culture.BasicTroop, prisoner = PrisonerTroop;
            void Make(Action<PartyScreenLogic.PartyCommand> fill)
            {
                var command = new PartyScreenLogic.PartyCommand();
                fill(command);
                logic.AddCommand(command);
            }
            Make(c => c.FillForUpgradeTroop(own, PartyScreenLogic.TroopType.Member, troop, 2, 0, -1));
            Make(c => c.FillForRecruitTroop(own, PartyScreenLogic.TroopType.Prisoner, prisoner, 2, -1));
            Make(c => c.FillForTransferTroop(own, PartyScreenLogic.TroopType.Member, troop, 1, 0, -1));
            Make(c => c.FillForTransferTroop(own, PartyScreenLogic.TroopType.Prisoner, prisoner, 1, 0, -1));
        }

        private static void Develop(Hero hero)
        {
            // The screen's view model without the screen; its Done does the same.
            var screen = new CharacterDeveloperVM(() => { });
            CharacterDeveloperHeroItemVM item = screen.HeroList.First(h => h.Hero == hero);
            SkillVM perkSkill = item.Skills.First(s => s.Perks.Any(p => p.CurrentState == PerkVM.PerkStates.EarnedButNotSelected));
            PerkVM perk = perkSkill.Perks.First(p => p.CurrentState == PerkVM.PerkStates.EarnedButNotSelected);
            perk.ExecuteStartSelection();
            _perk = perk.Perk;
            CharacterAttributeItemVM attribute = item.Attributes.First(a => a.CanAddPoint);
            _attribute = attribute.AttributeType;
            _attributeWanted = hero.GetAttributeValue(_attribute) + 1;
            attribute.ExecuteAddAttributePoint();
            SkillVM skill = item.Skills.First(s => s.CanAddFocus);
            _skill = skill.Skill;
            _focusWanted = hero.HeroDeveloper.GetFocus(_skill) + 1;
            skill.ExecuteAddFocus();
            ModLog.Info($"[Dev] Screens: choose {_perk.StringId}, {_attribute.StringId}, {_skill.StringId}");
            screen.ApplyAllChanges();
            Checks.Check("development waits for the host", !hero.GetPerkValue(_perk) && hero.GetAttributeValue(_attribute) == _attributeWanted - 1, _perk.StringId);
        }

        private static void Remember(MobileParty party, Hero hero)
        {
            _membersBefore = Describe(party.MemberRoster);
            _prisonersBefore = Describe(party.PrisonRoster);
            _gold = hero.Gold;
        }

        private static bool Unchanged(MobileParty party) =>
            Describe(party.MemberRoster) == _membersBefore && Describe(party.PrisonRoster) == _prisonersBefore;

        private static string Describe(TroopRoster roster)
        {
            var parts = new List<string>();
            for (int i = 0; i < roster.Count; i++)
            {
                TroopRosterElement e = roster.GetElementCopyAtIndex(i);
                if (e.Number > 0) parts.Add($"{e.Number} {e.Character.StringId}");
            }
            return string.Join(", ", parts);
        }

        private static void Fail(string what, string details)
        {
            Checks.Check(what, false, details);
            _step = 99;
        }

        private static void Next(double t)
        {
            _step++;
            _at = t;
        }
    }
}

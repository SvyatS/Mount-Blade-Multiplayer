using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.GameMenu.Overlay;
using TaleWorlds.Core;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Talks with the people of a town (M2.6a, M2.6d):
    ///   MBMP_DEV_TALKS=1 (host): gives the player gold, brings them to a town, a wanderer into that town
    ///     and one of its notables on good terms with the player.
    ///   MBMP_CLIENT_TALKS=1 (client): enters the town, finds both in the menu's list of people, hires the
    ///     wanderer, and has the notable start and stop supporting the clan. Results: "[Dev] Talks CHECK".
    /// </summary>
    internal static class DevTalksScenario
    {
        private const int Gold = 60000;
        private static readonly bool HostSide = Environment.GetEnvironmentVariable("MBMP_DEV_TALKS") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_TALKS") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Talks");

        private static bool _prepared;
        private static int _step;
        private static double _start = -1, _at, _nextLine;
        private static Settlement _town;
        private static Hero _wanderer, _notable;
        private static int _gold;

        public static void Tick()
        {
            if (Campaign.Current == null) return;
            if (HostSide && !_prepared && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0) Prepare();
            if (!Enabled || !CoopSession.IsClientInGame || MobileParty.MainParty == null) return;
            double t = Clock.Elapsed.TotalSeconds;
            if (_start < 0) _start = _at = t;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Talks: step {_step} failed", ex);
                Fail("no errors", ex.Message);
            }
            if (_step == 99) Checks.Finish();
        }

        private static Settlement NearestTown(MobileParty party) =>
            Settlement.All.Where(s => s.IsTown && !s.IsUnderSiege && !FactionManager.IsAtWarAgainstFaction(s.MapFaction, party.MapFaction))
                .OrderBy(s => s.GatePosition.DistanceSquared(party.Position)).First();

        private static void Prepare()
        {
            _prepared = true;
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            Settlement town = NearestTown(party);
            party.Position = town.GatePosition;
            Hero wanderer = Hero.AllAliveHeroes.First(h => h.IsWanderer && h.CompanionOf == null && h.PartyBelongedTo == null && !h.IsPrisoner && h.CurrentSettlement != null);
            TeleportHeroAction.ApplyImmediateTeleportToSettlement(wanderer, town);
            Hero notable = town.Notables.First(n => n.SupporterOf == null);
            notable.SetPersonalRelation(hero, 60);
            GiveGoldAction.ApplyBetweenCharacters(null, hero, Gold, disableNotification: true);
            CoopSession.Touch(new object[] { hero, party, wanderer, notable, town });
            ModLog.Info($"[Dev] Talks: {party.StringId} at {town.StringId} ({town.Name}); wanderer {wanderer.StringId} ({wanderer.Name}), notable {notable.StringId} ({notable.Name})");
        }

        private static void Step(double t)
        {
            MobileParty party = MobileParty.MainParty;
            Hero hero = Hero.MainHero;
            switch (_step)
            {
                case 0 when t >= _at + 8 && hero.Gold >= Gold:
                    _town = NearestTown(party);
                    ModLog.Info($"[Dev] Talks: go to {_town.StringId}, {_town.GatePosition.Distance(party.Position):F1} away");
                    party.SetMoveGoToSettlement(_town, MobileParty.NavigationType.Default, false);
                    Next(t);
                    break;
                case 0 when t >= _at + 60:
                    Fail("gold from the host", hero.Gold.ToString());
                    break;
                case 1 when _notable == null && Menu == "town" && t >= _at + 5:
                {
                    List<Hero> people = PeopleOf(new SettlementMenuOverlayVM(GameMenu.MenuOverlayType.SettlementWithBoth));
                    _notable = people.FirstOrDefault(h => h.IsNotable && h.GetRelation(hero) >= 50);
                    Checks.Check("the town's menu lists the notables", _town.Notables.All(people.Contains), string.Join(", ", people.Select(h => h.StringId)));
                    if (!Checks.Check("one is a friend", _notable != null, string.Join(", ", people.Select(h => $"{h.StringId} {h.GetRelation(hero)}"))))
                    {
                        _step = 99;
                        break;
                    }
                    Choose("town_backstreet");
                    break;
                }
                case 1 when _notable != null && Menu == "town_backstreet":
                {
                    // The menu's own overlay, as the player sees it.
                    var overlay = new SettlementMenuOverlayVM(GameMenu.MenuOverlayType.SettlementWithBoth);
                    List<Hero> people = PeopleOf(overlay);
                    _wanderer = people.FirstOrDefault(h => h.IsWanderer && h.CompanionOf == null);
                    if (!Checks.Check("a wanderer in the tavern district", _wanderer != null, string.Join(", ", people.Select(h => h.StringId))))
                    {
                        _step = 99;
                        break;
                    }
                    _gold = hero.Gold;
                    StartTalk(overlay, _wanderer, "main_option_faction_hire", "player_companion_hire_response_1");
                    Next(t);
                    break;
                }
                case 1 when t >= _at + 60:
                    Fail("the menus of the town", $"menu {Menu} after 60 s");
                    break;
                case 2 when _line >= _script.Length && !Talking || t >= _at + 60:
                    if (_line == 0) Checks.Check("talked to the wanderer", false, "said " + string.Join(", ", Said));
                    if (_wanderer.PartyBelongedTo != party && t < _at + 60) break; // on its way from the host
                    Checks.Check("the host hired the wanderer", Conversations.LastResult?.Applied == true, Conversations.LastResult?.ToString() ?? "no answer");
                    Checks.Check("companion in the party", _wanderer.CompanionOf == Clan.PlayerClan && _wanderer.PartyBelongedTo == party && party.MemberRoster.Contains(_wanderer.CharacterObject),
                                 $"{_wanderer.StringId}: companion of {_wanderer.CompanionOf?.StringId ?? "-"}, party {_wanderer.PartyBelongedTo?.StringId ?? "-"}");
                    Checks.Check("the wanderer was paid", hero.Gold < _gold, $"{_gold} -> {hero.Gold}");
                    Checks.Check("the player was told", PlayerNotices.Shown >= 2 && PlayerNotices.LastQuick.Contains(_wanderer.FirstName.ToString()), $"{PlayerNotices.Shown} messages, \"{PlayerNotices.LastQuick}\"");
                    if (Talking) Campaign.Current.ConversationManager.EndConversation();
                    Next(t);
                    break;
                case 2:
                case 4:
                case 6:
                    Talk(t);
                    break;
                case 3 when t >= _at + 3:
                    Checks.Check("back in the menu", Menu == "town_backstreet", Menu);
                    Choose("town_backstreet_back");
                    _gold = hero.Gold;
                    StartTalk(null, _notable, "notable_support_request", "notable_support_player_decision_accept", "player_is_leaving_neutral_or_friendly");
                    Next(t);
                    break;
                case 5 when _notable.SupporterOf == Clan.PlayerClan || t >= _at + 10:
                    Checks.Check("the notable supports the clan", _notable.SupporterOf == Clan.PlayerClan && Clan.PlayerClan.SupporterNotables.Contains(_notable) && hero.Gold <= _gold - 20000,
                                 $"{_notable.SupporterOf?.StringId ?? "-"}, gold {_gold} -> {hero.Gold}; {Conversations.LastResult}");
                    StartTalk(null, _notable, "notable_support_end", "notable_support_end_agreement");
                    Next(t);
                    break;
                case 7 when _notable.SupporterOf == null || t >= _at + 10:
                    Checks.Check("the notable no longer supports the clan", _notable.SupporterOf == null && Clan.PlayerClan.SupporterNotables.Count == 0, $"{_notable.SupporterOf?.StringId ?? "-"}; {Conversations.LastResult}");
                    Next(t);
                    break;
                case 8 when t >= _at + 25: // the desync check goes round
                    Checks.Check("still in the town's menu", Menu == "town" && !Talking, Menu);
                    _step = 99;
                    break;
            }
        }

        private static string Menu => Campaign.Current.CurrentMenuContext?.GameMenu?.StringId ?? "-";

        private static List<Hero> PeopleOf(SettlementMenuOverlayVM overlay) => overlay.CharacterList.Select(c => c.Character.HeroObject).ToList();

        private static void Choose(string option)
        {
            MenuContext menu = Campaign.Current.CurrentMenuContext;
            GameMenuOption found = menu.GameMenu.MenuOptions.First(o => o.IdString == option);
            Checks.Check($"option {option}", found.GetConditionsHold(Game.Current, menu) && found.IsEnabled, Menu);
            found.RunConsequence(menu);
        }

        // ------------------------------------------------------------ talking

        private static string[] _script = new string[0];
        private static int _line;
        private static readonly List<string> Said = new List<string>();

        private static bool Talking => Campaign.Current.ConversationManager.IsConversationInProgress;

        /// <summary>Through the overlay's "Talk" where given, else directly.</summary>
        private static void StartTalk(SettlementMenuOverlayVM overlay, Hero hero, params string[] script)
        {
            _script = script;
            _line = 0;
            Said.Clear();
            ModLog.Info($"[Dev] Talks: talk to {hero.StringId} ({hero.Name})");
            if (overlay == null)
            {
                SettlementTalks.Open(hero);
                return;
            }
            overlay.CharacterList.First(c => c.Character == hero.CharacterObject).ExecuteSetAsContextMenuItem();
            overlay.ContextList.First().ExecuteAction();
            Checks.Check("\"Talk\" opens a conversation on the map", Talking && TaleWorlds.MountAndBlade.Mission.Current == null, hero.StringId);
        }

        /// <summary>Says the next line of the script as soon as it can be chosen; before the first one, whatever there is.</summary>
        private static void Talk(double t)
        {
            if (!Talking)
            {
                if (_line >= _script.Length || t >= _at + 5)
                {
                    if (_line < _script.Length) Checks.Check("talk to the end", false, $"stopped before {_script[_line]}; said {string.Join(", ", Said)}");
                    Next(t);
                }
                return;
            }
            if (t >= _at + 60)
            {
                Checks.Check("talk to the end", false, $"stuck before {(_line < _script.Length ? _script[_line] : "the end")}; said {string.Join(", ", Said)}");
                Campaign.Current.ConversationManager.EndConversation();
                Next(t);
                return;
            }
            if (t < _nextLine) return;
            _nextLine = t + 0.7;
            ConversationManager conversation = Campaign.Current.ConversationManager;
            List<ConversationSentenceOption> options = conversation.CurOptions;
            if (options.Count == 0)
            {
                conversation.ContinueConversation();
                return;
            }
            string line = _line < _script.Length ? _script[_line] : null;
            if (line != null && options.Any(o => o.Id == line && o.IsClickable)) _line++;
            else if (_line == 0 && options.Any(o => o.IsClickable && o.Id != "player_is_leaving_neutral_or_friendly")) line = options.First(o => o.IsClickable).Id;
            else return;
            ModLog.Info($"[Dev] Talks: say {line} (options {string.Join(", ", options.Select(o => o.Id + (o.IsClickable ? "" : "(off)")))})");
            Said.Add(line);
            conversation.DoOption(line);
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

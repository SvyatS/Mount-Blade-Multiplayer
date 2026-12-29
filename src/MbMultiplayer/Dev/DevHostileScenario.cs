using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Library;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Hostile encounters of a remote player (D30):
    ///   MBMP_DEV_HOSTILE=1 (host): gives the player soldiers and brings bandits next to them; once the
    ///     player has beaten these, sends others to attack, twice.
    ///   MBMP_CLIENT_HOSTILE=1 (client): attacks the bandits and sends the troops; gets away from the
    ///     second party; surrenders to the third. Choices go through the menu's own options.
    ///     Results: "[Dev] Hostile CHECK".
    /// </summary>
    internal static class DevHostileScenario
    {
        private static readonly bool HostSide = Environment.GetEnvironmentVariable("MBMP_DEV_HOSTILE") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_HOSTILE") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Hostile");
        private static readonly HashSet<MobileParty> Used = new HashSet<MobileParty>();

        private static int _hostStep, _step;
        private static double _hostAt, _start = -1, _at, _nextLog;
        private static MobileParty _attacker, _prey;
        private static int _men, _cost, _prisoners;
        private static bool _sawBattle;

        private static string Menu => Campaign.Current.CurrentMenuContext?.GameMenu?.StringId;

        public static void Tick()
        {
            if (Campaign.Current == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (HostSide && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0) TickHost(now);
            if (!Enabled || !CoopSession.IsClientInGame || MobileParty.MainParty == null) return;
            if (_start < 0) _start = now;
            double t = now - _start;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Hostile: step {_step} failed", ex);
                _step = 99;
            }
            if (_step == 99) Checks.Finish();
            if (now < _nextLog) return;
            _nextLog = now + 10;
            MobileParty party = MobileParty.MainParty;
            ModLog.Info($"[Dev] Hostile t={t:F0}s step {_step}: men {party.MemberRoster.TotalManCount}, menu {Menu ?? "-"}, battle {party.MapEvent != null}, " +
                        $"offer {ClientBattles.Offer?.ToString() ?? "-"}, prisoner {Hero.MainHero.IsPrisoner}, {party.DefaultBehavior} -> {party.TargetParty?.StringId ?? "-"}");
        }

        // ------------------------------------------------------------ host

        private static void TickHost(double now)
        {
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            switch (_hostStep)
            {
                case 0:
                    Reinforce(party, hero, 25);
                    Bring(party, p => p.MemberRoster.TotalManCount <= 12);
                    _hostStep = 1;
                    break;
                case 1 when party.MapEvent != null:
                    _hostStep = 2;
                    break;
                case 2 when party.MapEvent == null:
                    _hostStep = 3;
                    _hostAt = now;
                    break;
                case 3 when now >= _hostAt + 10:
                    Reinforce(party, hero, 15);
                    _attacker = Bring(party, p => p.MemberRoster.TotalManCount >= 5);
                    _hostStep = 4;
                    break;
                case 4 when RemoteBattles.IsChoosing(party):
                    _hostStep = 5;
                    break;
                case 5 when !RemoteBattles.IsChoosing(party):
                    _hostStep = 6;
                    _hostAt = now;
                    break;
                case 6 when now >= _hostAt + 10:
                    _attacker = Bring(party, p => p.MemberRoster.TotalManCount >= 5);
                    _hostStep = 7;
                    break;
                case 7 when RemoteBattles.IsChoosing(party):
                    _hostStep = 8;
                    break;
            }
            if ((_hostStep == 4 || _hostStep == 7) && _attacker.IsActive && _attacker.MapEvent == null && _attacker.TargetParty != party)
            {
                _attacker.Ai.SetDoNotMakeNewDecisions(true);
                _attacker.SetMoveEngageParty(party, MobileParty.NavigationType.Default);
            }
        }

        private static void Reinforce(MobileParty party, Hero hero, int men)
        {
            party.MemberRoster.AddToCounts(hero.Culture.EliteBasicTroop, men);
            CoopSession.Touch(new object[] { party, party.Party });
        }

        private static MobileParty Bring(MobileParty party, Func<MobileParty, bool> fits)
        {
            MobileParty bandits = MobileParty.All
                .Where(p => p.IsActive && p.IsBandit && !Used.Contains(p) && p.MapEvent == null && p.CurrentSettlement == null && !p.IsCurrentlyAtSea && p.LeaderHero == null && fits(p))
                .OrderBy(p => p.Position.DistanceSquared(party.Position)).First();
            Used.Add(bandits);
            bandits.Position = NavigationHelper.FindReachablePointAroundPosition(party.Position, MobileParty.NavigationType.Default, 3f, 2f);
            bandits.SetMoveModeHold();
            ModLog.Info($"[Dev] Hostile: {bandits.StringId} ({bandits.MemberRoster.TotalManCount}) brought to the player");
            return bandits;
        }

        // ------------------------------------------------------------ client

        private static void Step(double t)
        {
            MobileParty party = MobileParty.MainParty;
            Hero hero = Hero.MainHero;
            EncounterOffer offer = ClientBattles.Offer;
            switch (_step)
            {
                // 1. Attack and win.
                case 0 when t >= 8:
                    _prey = MobileParty.All.Where(p => p.IsActive && p.IsBandit && p.MapEvent == null && p.CurrentSettlement == null)
                        .OrderBy(p => p.Position.DistanceSquared(party.Position)).First();
                    ModLog.Info($"[Dev] Hostile: attack {_prey.StringId}, {_prey.Position.Distance(party.Position):F1} away");
                    party.SetMoveEngageParty(_prey, MobileParty.NavigationType.Default);
                    Next(t);
                    break;
                case 1 when offer != null && Menu == ClientBattles.ChoiceMenu:
                    Checks.Check("caught the enemy", offer.PlayerAttacks && offer.CanFight, offer.ToString());
                    _men = party.MemberRoster.TotalManCount;
                    _prisoners = party.PrisonRoster.TotalManCount;
                    Choose(ClientBattles.SendTroopsOption);
                    Next(t);
                    break;
                case 1 when t >= _at + 90:
                    Fail("caught the enemy", $"no encounter in 90 s, {_prey.Position.Distance(party.Position):F1} from {_prey.StringId}");
                    break;
                case 2 when ClientBattles.LastResult == null:
                    _sawBattle |= party.MapEvent != null && Menu == ClientBattles.BattleMenu;
                    if (t >= _at + 120) Fail("battle fought", $"no result in 120 s, battle {party.MapEvent != null}");
                    break;
                case 2:
                    Next(t);
                    break;
                case 3 when t >= _at + 5:
                {
                    EncounterResult result = ClientBattles.LastResult;
                    Checks.Check("battle seen on the client", _sawBattle, "menu and map event");
                    Checks.Check("battle won", result.Outcome == EncounterOutcome.Won && result.Renown > 0f, result.ToString());
                    Checks.Check("losses in the roster", party.MemberRoster.TotalManCount == _men - result.Died, $"{party.MemberRoster.TotalManCount} vs {_men} - {result.Died}");
                    Checks.Check("prisoners in the roster", party.PrisonRoster.TotalManCount == _prisoners + result.Prisoners, $"{party.PrisonRoster.TotalManCount} vs {_prisoners} + {result.Prisoners}");
                    Checks.Check("report shown, battle over", InformationManager.IsAnyInquiryActive() && party.MapEvent == null && Menu == null, $"menu {Menu ?? "-"}");
                    InformationManager.HideInquiry();
                    Next(t);
                    break;
                }

                // 2. Attacked: get away.
                case 4 when offer != null && Menu == ClientBattles.ChoiceMenu:
                    Checks.Check("attacked by bandits", !offer.PlayerAttacks && offer.RetreatCost > 0, offer.ToString());
                    _men = party.MemberRoster.TotalManCount;
                    _cost = offer.RetreatCost;
                    Choose(ClientBattles.RetreatOption);
                    Next(t);
                    break;
                case 4 when t >= _at + 120:
                    Fail("attacked by bandits", "no encounter in 120 s");
                    break;
                // The host's result and its roster come separately. As soon as they agree: a later daily
                // tick may take a deserter (the scenario puts the party over its size limit).
                case 5 when ClientBattles.LastResult != null && Menu == null && (party.MemberRoster.TotalManCount == _men - _cost || t >= _at + 10):
                    Checks.Check("got away", ClientBattles.LastResult.Outcome == EncounterOutcome.NoBattle && party.MemberRoster.TotalManCount == _men - _cost && Menu == null,
                                 $"{party.MemberRoster.TotalManCount} vs {_men} - {_cost}, menu {Menu ?? "-"}");
                    Next(t);
                    break;
                case 5 when t >= _at + 30:
                    Fail("got away", "no result in 30 s");
                    break;

                // 3. Attacked again: surrender.
                case 6 when offer != null && Menu == ClientBattles.ChoiceMenu:
                    Choose(ClientBattles.SurrenderOption);
                    Next(t);
                    break;
                case 6 when t >= _at + 120:
                    Fail("attacked again", "no encounter in 120 s");
                    break;
                case 7 when hero.IsPrisoner && t >= _at + 8:
                    Checks.Check("surrendered: prisoner", Menu == "prisoner_wait" && !party.IsActive && party.LeaderHero == null, $"menu {Menu ?? "-"}, active {party.IsActive}");
                    Checks.Check("surrendered: no soldiers left", party.MemberRoster.TotalManCount == 0, $"{party.MemberRoster.TotalManCount} men");
                    Checks.Check("surrendered: told so", ClientBattles.LastResult?.Outcome == EncounterOutcome.Lost, ClientBattles.LastResult?.ToString() ?? "no result");
                    _step = 99;
                    break;
                case 7 when t >= _at + 40:
                    Fail("surrendered: prisoner", $"menu {Menu ?? "-"}, result {ClientBattles.LastResult?.ToString() ?? "-"}");
                    break;
            }
        }

        private static void Choose(string option)
        {
            var context = Campaign.Current.CurrentMenuContext;
            var chosen = context.GameMenu.MenuOptions.First(o => o.IdString == option);
            bool usable = chosen.GetConditionsHold(Game, context) && chosen.IsEnabled;
            Checks.Check($"option {option}", usable, usable ? "enabled" : "hidden or disabled");
            chosen.RunConsequence(context);
        }

        private static TaleWorlds.Core.Game Game => TaleWorlds.Core.Game.Current;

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

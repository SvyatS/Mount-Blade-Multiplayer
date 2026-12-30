using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Screens;
using MbMultiplayer.Session;
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement.Categories;
using TaleWorlds.Core;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// The clan screen (M2.6d, M2.6e):
    ///   MBMP_DEV_CLAN=1 (host): the player gets gold, soldiers, two companions in their party and the nearest town.
    ///   MBMP_CLIENT_CLAN=1 (client): opens the clan screen; gives the first companion a role, has the second
    ///     form a party, limits its wages, makes the first governor and calls them back, renames clan and
    ///     companion, disbands the party. Results: "[Dev] Clan CHECK".
    /// </summary>
    [UsesGameApi]
    internal static class DevClanScenario
    {
        private const int Gold = 30000, Soldiers = 12, Limit = 700;
        private const string ClanName = "Coop Testers", HeroName = "Tester";
        private static readonly bool HostSide = Environment.GetEnvironmentVariable("MBMP_DEV_CLAN") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_CLAN") == "1";
        private static readonly MethodInfo AssignRole = GameApi.Method(typeof(ClanPartiesVM), "AssignHeroToRole");
        private static readonly MethodInfo CreateParty = GameApi.Method(typeof(ClanPartiesVM), "CreateNewClanParty");
        private static readonly MethodInfo DisbandParty = GameApi.Method(typeof(ClanPartiesVM), "OnDisbandCurrentParty");
        private static readonly MethodInfo NameClan = GameApi.Method(typeof(ClanManagementVM), "OnChangeClanNameDone");
        private static readonly MethodInfo NameHero = GameApi.Method(typeof(ClanLordItemVM), "OnNamingHeroOver");
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Clan");

        private static bool _prepared;
        private static int _step, _gold;
        private static double _start = -1, _at;
        private static Hero _first, _second;
        private static Settlement _town;
        private static MobileParty _party;
        private static CommandResult _answered;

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
                ModLog.Error($"[Dev] Clan: step {_step} failed", ex);
                Fail("no errors", (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message);
            }
            if (_step == 99) Checks.Finish();
        }

        private static void Prepare()
        {
            _prepared = true;
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            Settlement town = Settlement.All.Where(s => s.IsTown && !s.IsUnderSiege && s.OwnerClan.Kingdom != null && s.OwnerClan != Clan.PlayerClan && s.OwnerClan.Kingdom != Clan.PlayerClan.Kingdom)
                .OrderBy(s => s.GatePosition.DistanceSquared(party.Position)).First();
            hero.Clan.AddRenown(1000, shouldNotify: false);
            ChangeKingdomAction.ApplyByJoinToKingdom(hero.Clan, town.OwnerClan.Kingdom, showNotification: false);
            ChangeOwnerOfSettlementAction.ApplyByGift(town, hero);
            party.Position = town.GatePosition;
            party.MemberRoster.AddToCounts(hero.Culture.BasicTroop, Soldiers);
            GiveGoldAction.ApplyBetweenCharacters(null, hero, Gold, disableNotification: true);
            foreach (Hero companion in Hero.AllAliveHeroes.Where(h => h.IsWanderer && h.CompanionOf == null && h.PartyBelongedTo == null && !h.IsPrisoner && h.CurrentSettlement != null).Take(2).ToList())
            {
                AddCompanionAction.Apply(hero.Clan, companion);
                AddHeroToPartyAction.Apply(companion, party, false);
                CoopSession.Touch(new object[] { companion });
            }
            CoopSession.Touch(new object[] { hero, hero.Clan, party, party.Party, party.MemberRoster, town, town.Town });
            ModLog.Info($"[Dev] Clan: {party.StringId} at {town.StringId} ({town.Name}), companions {string.Join(", ", hero.Clan.Companions.Select(c => c.StringId))}");
        }

        private static bool Answered => ClientClan.LastResult != null && ClientClan.LastResult != _answered;

        private static void Step(double t)
        {
            MobileParty party = MobileParty.MainParty;
            Hero hero = Hero.MainHero;
            Clan clan = Clan.PlayerClan;
            ClanManagementVM screen = ClientClan.Screen;
            switch (_step)
            {
                case 0 when t >= _at + 8 && hero.Gold >= Gold && clan.Companions.Count(c => c.PartyBelongedTo == party) >= 2 && clan.Settlements.Any(s => s.IsTown):
                    _first = clan.Companions[0];
                    _second = clan.Companions[1];
                    _town = clan.Settlements.First(s => s.IsTown);
                    GameStateManager.Current.PushState(GameStateManager.Current.CreateState<ClanState>());
                    Next(t);
                    break;
                case 0 when t >= _at + 60:
                    Fail("gold, companions and a town from the host", $"{hero.Gold}, {clan.Companions.Count} companions, {clan.Settlements.Count} settlements");
                    break;

                case 1 when screen != null && t >= _at + 2:
                    Checks.Check("the clan screen opened", GameStateManager.Current.ActiveState is ClanState && screen.ClanParties.Parties.Count > 0, $"{screen.ClanParties.Parties.Count} parties");
                    screen.ClanParties.SelectParty(party.Party);
                    AssignRole.Invoke(screen.ClanParties, new object[] { _first, PartyRole.Scout });
                    Next(t);
                    break;
                case 1 when t >= _at + 20:
                    Fail("the clan screen opened", GameStateManager.Current.ActiveState?.GetType().Name);
                    break;
                case 2 when Answered && (HasRole(_first) || t >= _at + 10):
                {
                    Result("the first companion is the scout", HasRole(_first), string.Join(", ", party.GetHeroPartyRoles(_first)));
                    _gold = hero.Gold;
                    CreateParty.Invoke(screen.ClanParties, new object[] { _second, 5000 });
                    PartyScreenLogic logic = PartyScreenHelper.GetActivePartyState().PartyScreenLogic;
                    var move = new PartyScreenLogic.PartyCommand();
                    move.FillForTransferTroop(PartyScreenLogic.PartyRosterSide.Right, PartyScreenLogic.TroopType.Member, hero.Culture.BasicTroop, 4, 0, -1);
                    logic.AddCommand(move);
                    PartyScreenHelper.CloseScreen(isForced: false);
                    Next(t);
                    break;
                }
                case 3 when ClientPartyScreen.LastResult != null && (_second.PartyBelongedTo != null && _second.PartyBelongedTo != party && hero.Gold < _gold || t >= _at + 15):
                {
                    _party = _second.PartyBelongedTo;
                    bool made = _party != null && _party != party && _party.LeaderHero == _second && _party.ActualClan == clan;
                    Checks.Check("the second companion leads a party", made && ClientPartyScreen.LastResult.Applied, $"{_party?.StringId ?? "-"}; {ClientPartyScreen.LastResult}");
                    if (!made)
                    {
                        _step = 99;
                        break;
                    }
                    Checks.Check("with the chosen soldiers", _party.MemberRoster.GetTroopCount(hero.Culture.BasicTroop) >= 4 && party.MemberRoster.GetTroopCount(hero.Culture.BasicTroop) <= Soldiers,
                                 $"{_party.MemberRoster.TotalManCount} men, the player has {party.MemberRoster.TotalManCount}");
                    Checks.Check("the player paid", hero.Gold < _gold, $"{_gold} -> {hero.Gold}");
                    _party.SetWagePaymentLimit(Limit + 100); // the slider on its way
                    _party.SetWagePaymentLimit(Limit);
                    Next(t);
                    break;
                }
                case 4 when Answered && (_party.PaymentLimit == Limit || t >= _at + 10):
                    Result("wages limited", _party.PaymentLimit == Limit, _party.PaymentLimit.ToString());
                    Checks.Check("the screen shows the new party", screen.ClanParties.Parties.Any(p => p.Party == _party.Party), $"{screen.ClanParties.Parties.Count} parties");
                    _second.CanRaid = false; // the screen's switch
                    ChangeGovernorAction.Apply(_town.Town, _first); // what the screen calls after its question
                    Next(t);
                    break;
                case 5 when Answered && (_town.Town.Governor == _first || t >= _at + 90):
                    Result("the first companion governs the town", _town.Town.Governor == _first, $"{_town.Town.Governor?.StringId ?? "-"}, {_first.HeroState}");
                    Checks.Check("the companion's party may not raid", !_second.CanRaid && _second.CanJoinArmy, $"raid {_second.CanRaid}, armies {_second.CanJoinArmy}");
                    Checks.Check("and is no longer the scout", !HasRole(_first), string.Join(", ", party.GetHeroPartyRoles(_first)));
                    TeleportHeroAction.ApplyDelayedTeleportToParty(_first, party);
                    Next(t);
                    break;
                case 6 when Answered && (_first.PartyBelongedTo == party || t >= _at + 90):
                    Result("called back to the party", _first.PartyBelongedTo == party && _town.Town.Governor == null, $"{_first.PartyBelongedTo?.StringId ?? "-"}, {_first.HeroState}, governor {_town.Town.Governor?.StringId ?? "-"}");
                    NameClan.Invoke(screen, new object[] { ClanName });
                    Next(t);
                    break;
                case 7 when Answered && (clan.Name.ToString().Contains(ClanName) || t >= _at + 10):
                    Result("the clan renamed", clan.Name.ToString().Contains(ClanName), clan.Name.ToString());
                    ClanLordItemVM item = screen.ClanMembers.Companions.First(c => c.GetHero() == _first);
                    NameHero.Invoke(item, new object[] { HeroName });
                    Next(t);
                    break;
                case 8 when Answered && (_first.Name.ToString().Contains(HeroName) || t >= _at + 10):
                    Result("the companion renamed", _first.Name.ToString().Contains(HeroName), _first.Name.ToString());
                    screen.ClanParties.SelectParty(_party.Party);
                    DisbandParty.Invoke(screen.ClanParties, null);
                    Next(t);
                    break;
                case 9 when Answered && (Disbanding && _party.LeaderHero == null || t >= _at + 10):
                    Result("the party is being disbanded", Disbanding && _party.LeaderHero == null, $"active {_party.IsActive}, disbanding {_party.IsDisbanding}, leader {_party.LeaderHero?.StringId ?? "-"}");
                    Next(t);
                    break;
                case 10 when t >= _at + 5:
                    GameStateManager.Current.PopState();
                    Next(t);
                    break;
                case 11 when t >= _at + 25: // the desync check goes round
                    Checks.Check("back on the map", GameStateManager.Current.ActiveState is MapState, GameStateManager.Current.ActiveState?.GetType().Name);
                    _step = 99;
                    break;

                default:
                    if (_step >= 2 && _step <= 9 && t >= _at + 100) Fail("an answer from the host", $"step {_step}: none in 100 s");
                    break;
            }
        }

        /// <summary>The game waits a day for a new leader first; the screen already calls it disbanding.</summary>
        private static bool Disbanding =>
            !_party.IsActive || _party.IsDisbanding || Campaign.Current.GetCampaignBehavior<IDisbandPartyCampaignBehavior>().IsPartyWaitingForDisband(_party);

        private static bool HasRole(Hero hero) => MobileParty.MainParty.GetHeroPartyRoles(hero).Contains(PartyRole.Scout);

        private static void Result(string what, bool ok, string details)
        {
            Checks.Check(what, ok && ClientClan.LastResult.Applied, $"{details}; {ClientClan.LastResult}");
            _answered = ClientClan.LastResult;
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

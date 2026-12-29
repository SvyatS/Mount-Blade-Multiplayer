using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Screens;
using MbMultiplayer.Session;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.GameMenu.Overlay;
using TaleWorlds.Core;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Party screens with another side (M2.6b): garrison, dungeon, ransom, a party of the clan.
    ///   MBMP_DEV_GARRISON=1 (host): the player joins the kingdom of the nearest town and gets soldiers
    ///     and prisoners; a companion leads a party that waits in that town. Once the player has no
    ///     prisoners left the town becomes theirs, without a garrison.
    ///   MBMP_CLIENT_GARRISON=1 (client): leaves soldiers and prisoners with the ally, ransoms the other
    ///     prisoners; then manages the garrison and the dungeon of the same town as its owner, and the
    ///     companion's party. Results: "[Dev] Garrison CHECK".
    /// </summary>
    internal static class DevGarrisonScenario
    {
        private const int Soldiers = 14, Prisoners = 9;
        private static readonly bool HostSide = Environment.GetEnvironmentVariable("MBMP_DEV_GARRISON") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_GARRISON") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Garrison");

        private static CharacterObject PrisonerTroop => CharacterObject.All.First(c => c.StringId == "looter");

        public static void Tick()
        {
            if (Campaign.Current == null) return;
            if (HostSide && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0)
            {
                if (!_prepared) Prepare();
                else if (!_given) GiveTown();
            }
            if (!Enabled || !CoopSession.IsClientInGame || MobileParty.MainParty == null) return;
            double t = Clock.Elapsed.TotalSeconds;
            if (_start < 0) _start = _at = t;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Garrison: step {_step} failed", ex);
                Fail("no errors", ex.Message);
            }
            if (_step == 99) Checks.Finish();
        }

        // ------------------------------------------------------------ host

        private static bool _prepared, _given;
        private static Settlement _hostTown;

        private static void Prepare()
        {
            _prepared = true;
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            _hostTown = Settlement.All.Where(s => s.IsTown && !s.IsUnderSiege && s.OwnerClan.Kingdom != null && s.OwnerClan != Clan.PlayerClan && s.OwnerClan.Kingdom != Clan.PlayerClan.Kingdom)
                .OrderBy(s => s.GatePosition.DistanceSquared(party.Position)).First();
            // The gates of keeps open to clans of some renown.
            hero.Clan.AddRenown(1000, shouldNotify: false);
            ChangeKingdomAction.ApplyByJoinToKingdom(hero.Clan, _hostTown.OwnerClan.Kingdom, showNotification: false);
            party.Position = _hostTown.GatePosition;
            CharacterObject troop = hero.Culture.BasicTroop;
            party.MemberRoster.AddToCounts(troop, Soldiers);
            party.PrisonRoster.AddToCounts(PrisonerTroop, Prisoners);

            Hero companion = Hero.AllAliveHeroes.First(h => h.IsWanderer && h.CompanionOf == null && h.PartyBelongedTo == null && !h.IsPrisoner && h.CurrentSettlement != null);
            AddCompanionAction.Apply(hero.Clan, companion);
            TeleportHeroAction.ApplyImmediateTeleportToSettlement(companion, _hostTown);
            MobileParty second = MobilePartyHelper.CreateNewClanMobileParty(companion, hero.Clan);
            second.MemberRoster.AddToCounts(troop, 3);
            second.Ai.SetDoNotMakeNewDecisions(true);
            if (second.CurrentSettlement == null) EnterSettlementAction.ApplyForParty(second, _hostTown);
            second.SetMoveModeHold();
            CoopSession.Touch(new object[] { hero, hero.Clan, party, party.Party, party.MemberRoster, party.PrisonRoster, companion, second, second.Party, second.MemberRoster, _hostTown });
            ModLog.Info($"[Dev] Garrison: {party.StringId} at {_hostTown.StringId} ({_hostTown.Name}), kingdom {hero.Clan.Kingdom?.StringId}; {second.StringId} of {companion.StringId} in {second.CurrentSettlement?.StringId ?? "-"}");
        }

        private static void GiveTown()
        {
            Hero hero = CoopPlayersBehavior.Current.RemotePlayerHeroes().First();
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            if (party == null || party.PrisonRoster.TotalManCount > 0) return;
            _given = true;
            ChangeOwnerOfSettlementAction.ApplyByGift(_hostTown, hero);
            if (_hostTown.Town.GarrisonParty != null) DestroyPartyAction.Apply(null, _hostTown.Town.GarrisonParty);
            CoopSession.Touch(new object[] { hero.Clan, _hostTown, _hostTown.Town, _hostTown.Party });
            ModLog.Info($"[Dev] Garrison: {_hostTown.StringId} belongs to {_hostTown.OwnerClan.StringId}, garrison {_hostTown.Town.GarrisonParty?.StringId ?? "none"}");
        }

        // ------------------------------------------------------------ client

        private static int _step;
        private static double _start = -1, _at;
        private static Settlement _town;
        private static CharacterObject _troop;
        private static int _own, _other, _gold;
        private static float _influence;
        private static CommandResult _answered;

        private static string Menu => Campaign.Current.CurrentMenuContext?.GameMenu?.StringId ?? "-";
        private static int Own => MobileParty.MainParty.MemberRoster.GetTroopCount(_troop);
        private static int OwnPrisoners => MobileParty.MainParty.PrisonRoster.GetTroopCount(PrisonerTroop);
        private static int Garrison => _town.Town.GarrisonParty?.MemberRoster.GetTroopCount(_troop) ?? 0;
        private static int Dungeon => _town.Party.PrisonRoster.GetTroopCount(PrisonerTroop);
        private static MobileParty Second => MobileParty.All.FirstOrDefault(p => p != MobileParty.MainParty && p.IsActive && p.ActualClan == Clan.PlayerClan && p.IsLordParty);

        private static bool Answered => ClientPartyScreen.LastResult != null && ClientPartyScreen.LastResult != _answered;

        private static void Step(double t)
        {
            MobileParty party = MobileParty.MainParty;
            Hero hero = Hero.MainHero;
            _troop = _troop ?? hero.Culture.BasicTroop;
            switch (_step)
            {
                case 0 when t >= _at + 8 && OwnPrisoners >= Prisoners && Second?.CurrentSettlement != null:
                    _town = Second.CurrentSettlement;
                    party.SetMoveGoToSettlement(_town, MobileParty.NavigationType.Default, false);
                    Next(t);
                    break;
                case 0 when t >= _at + 60:
                    Fail("soldiers, prisoners and a second party from the host", $"{OwnPrisoners} prisoners, party {Second?.StringId ?? "-"} in {Second?.CurrentSettlement?.StringId ?? "-"}");
                    break;

                // An ally's town.
                case 1 when Menu == "town" && t >= _at + 5:
                    Choose("town_keep");
                    Remember(Own, Garrison);
                    _influence = Clan.PlayerClan.Influence;
                    Choose("leave_troops_to_garrison");
                    Move(prisoners: false, _troop, 4);
                    Done("leaving soldiers");
                    Next(t);
                    break;
                case 1 when t >= _at + 60:
                    Fail("entered the town", $"menu {Menu} after 60 s");
                    break;
                case 2 when Answered && (Own == _own - 4 && Garrison >= _other + 4 || t >= _at + 10):
                    Result("4 soldiers left to the ally's garrison", Own == _own - 4 && Garrison >= _other + 4, $"{_own} -> {Own}, garrison {_other} -> {Garrison}");
                    Checks.Check("influence did not fall", Clan.PlayerClan.Influence >= _influence, $"{_influence:F1} -> {Clan.PlayerClan.Influence:F1}");
                    Choose("town_lords_hall_go_to_dungeon");
                    Remember(OwnPrisoners, Dungeon);
                    Choose("town_prison_leave_prisoners");
                    Move(prisoners: true, PrisonerTroop, 2);
                    Done("leaving prisoners");
                    Next(t);
                    break;
                case 3 when Answered && (OwnPrisoners == _own - 2 && Dungeon >= _other + 2 || t >= _at + 10):
                    Result("2 prisoners left in the ally's dungeon", OwnPrisoners == _own - 2 && Dungeon >= _other + 2, $"{_own} -> {OwnPrisoners}, dungeon {_other} -> {Dungeon}");
                    Choose("town_keep_dungeon_back");
                    Choose("town_castle_back");
                    Choose("town_backstreet");
                    Remember(OwnPrisoners, 0);
                    _gold = hero.Gold;
                    Choose("sell_some_prisoners");
                    Move(prisoners: true, PrisonerTroop, 3);
                    Done("ransom of some");
                    Next(t);
                    break;
                case 4 when Answered && (OwnPrisoners == _own - 3 && hero.Gold > _gold || t >= _at + 10):
                    Result("3 prisoners ransomed", OwnPrisoners == _own - 3 && hero.Gold > _gold, $"{_own} -> {OwnPrisoners}, gold {_gold} -> {hero.Gold}");
                    _gold = hero.Gold;
                    Choose("sell_all_prisoners");
                    Next(t);
                    break;
                case 5 when Answered && (OwnPrisoners == 0 && hero.Gold > _gold || t >= _at + 10):
                    Result("the other prisoners ransomed", party.PrisonRoster.TotalManCount == 0 && hero.Gold > _gold, $"{OwnPrisoners} left, gold {_gold} -> {hero.Gold}");
                    Next(t);
                    break;

                // The same town, now the player's, without a garrison party.
                case 6 when t >= _at + 5 && _town.OwnerClan == Clan.PlayerClan:
                    Checks.Check("the menu no longer offers a ransom", Campaign.Current.CurrentMenuContext.GameMenu.MenuOptions
                                     .Where(o => o.IdString == "sell_all_prisoners").All(o => !o.GetConditionsHold(Game.Current, Campaign.Current.CurrentMenuContext)), Menu);
                    Choose("town_backstreet_back");
                    Choose("town_keep");
                    Remember(Own, Garrison);
                    ModLog.Info($"[Dev] Garrison: garrison party {_town.Town.GarrisonParty?.StringId ?? "none"}");
                    Choose("manage_garrison");
                    Move(prisoners: false, _troop, 5);
                    Done("soldiers for an empty garrison");
                    Next(t);
                    break;
                case 6 when t >= _at + 40:
                    Fail("the town from the host", $"{_town.StringId} belongs to {_town.OwnerClan?.StringId}");
                    break;
                case 7 when Answered && (Own == _own - 5 && Garrison >= _other + 5 || t >= _at + 10):
                    Result("5 soldiers in the garrison", Own == _own - 5 && Garrison >= _other + 5, $"{_own} -> {Own}, garrison {_town.Town.GarrisonParty?.StringId ?? "none"} {_other} -> {Garrison}");
                    Remember(Own, Garrison);
                    Choose("manage_garrison");
                    Move(prisoners: false, _troop, -2);
                    Done("soldiers back");
                    Next(t);
                    break;
                case 8 when Answered && (Own == _own + 2 || t >= _at + 10):
                    Result("2 soldiers taken back", Own == _own + 2 && Garrison < _other, $"{_own} -> {Own}, garrison {_other} -> {Garrison}");
                    Choose("town_lords_hall_go_to_dungeon");
                    Remember(OwnPrisoners, Dungeon);
                    Choose("town_prison_manage_prisoners");
                    Move(prisoners: true, PrisonerTroop, -2);
                    Done("prisoners from the dungeon");
                    Next(t);
                    break;
                case 9 when Answered && (OwnPrisoners == _own + 2 || t >= _at + 10):
                    Result("2 prisoners taken from the dungeon", OwnPrisoners == _own + 2 && Dungeon < _other, $"{_own} -> {OwnPrisoners}, dungeon {_other} -> {Dungeon}");
                    Choose("town_keep_dungeon_back");
                    Choose("town_castle_back");
                    Next(t);
                    break;

                // The companion's party.
                case 10 when t >= _at + 3:
                {
                    MobileParty second = Second;
                    Remember(Own, second.MemberRoster.GetTroopCount(_troop));
                    var overlay = new SettlementMenuOverlayVM(GameMenu.MenuOverlayType.SettlementWithBoth);
                    GameMenuPartyItemVM item = overlay.PartyList.FirstOrDefault(p => p.Party == second.Party);
                    if (!Checks.Check("the companion's party in the town's list", item != null, string.Join(", ", overlay.PartyList.Select(p => p.Party?.Id))))
                    {
                        _step = 99;
                        break;
                    }
                    item.ExecuteSetAsContextMenuItem();
                    overlay.ContextList.First().ExecuteAction();
                    Move(prisoners: false, _troop, 2);
                    Move(prisoners: true, PrisonerTroop, 1);
                    Done("the companion's party");
                    Next(t);
                    break;
                }
                case 11 when Answered && (Own == _own - 2 && Second.PrisonRoster.GetTroopCount(PrisonerTroop) == 1 || t >= _at + 10):
                {
                    MobileParty second = Second;
                    Result("2 soldiers and a prisoner given to the companion", Own == _own - 2 && second.MemberRoster.GetTroopCount(_troop) == _other + 2 && second.PrisonRoster.GetTroopCount(PrisonerTroop) == 1,
                           $"{_own} -> {Own}, {second.StringId} {_other} -> {second.MemberRoster.GetTroopCount(_troop)}, {second.PrisonRoster.GetTroopCount(PrisonerTroop)} prisoners");
                    Next(t);
                    break;
                }
                case 12 when t >= _at + 25: // the desync check goes round
                    Checks.Check("still in the town's menu", Menu == "town" && !(GameStateManager.Current.ActiveState is PartyState), Menu);
                    _step = 99;
                    break;

                default:
                    if (_step >= 2 && _step <= 11 && _step != 6 && _step != 10 && t >= _at + 25) Fail("an answer from the host", $"step {_step}: none in 25 s");
                    break;
            }
        }

        private static void Remember(int own, int other)
        {
            _own = own;
            _other = other;
            _answered = ClientPartyScreen.LastResult;
        }

        private static void Result(string what, bool ok, string details)
        {
            Checks.Check(what, ok && ClientPartyScreen.LastResult.Applied, $"{details}; {ClientPartyScreen.LastResult}");
            _answered = ClientPartyScreen.LastResult;
        }

        private static void Choose(string option)
        {
            MenuContext menu = Campaign.Current.CurrentMenuContext;
            GameMenuOption found = menu.GameMenu.MenuOptions.First(o => o.IdString == option);
            string where = Menu;
            Checks.Check($"option {option}", found.GetConditionsHold(Game.Current, menu) && found.IsEnabled, $"{where}: {found.Tooltip}");
            found.RunConsequence(menu);
        }

        /// <summary>Moves troops in the open screen: out of the player's party, or into it when negative.</summary>
        private static void Move(bool prisoners, CharacterObject troop, int count)
        {
            PartyScreenLogic logic = PartyScreenHelper.GetActivePartyState().PartyScreenLogic;
            var side = count > 0 ? PartyScreenLogic.PartyRosterSide.Right : PartyScreenLogic.PartyRosterSide.Left;
            var type = prisoners ? PartyScreenLogic.TroopType.Prisoner : PartyScreenLogic.TroopType.Member;
            var command = new PartyScreenLogic.PartyCommand();
            command.FillForTransferTroop(side, type, troop, Math.Abs(count), 0, -1);
            logic.AddCommand(command);
        }

        private static void Done(string what)
        {
            PartyScreenLogic logic = PartyScreenHelper.GetActivePartyState().PartyScreenLogic;
            Checks.Check("Done is possible: " + what, logic.IsDoneActive(), logic.DoneReasonString ?? "");
            PartyScreenHelper.CloseScreen(isForced: false);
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

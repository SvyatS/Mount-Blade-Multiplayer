using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Session;
using MbMultiplayer.Trade;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Inventory;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.GameMenu.Recruitment;
using TaleWorlds.Core;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// MBMP_CLIENT_TRADE=1 (client): exercises M2.5b through the same calls the screens make —
    /// walk into the nearest town, open its market, buy goods and a weapon equipped at once, sell
    /// some back, cancel a purchase, discard in the party inventory — and checks after each step
    /// that gold, items and equipment are what the host reported. Results: "[Dev] Trade CHECK".
    /// </summary>
    internal static class DevTradeScenario
    {
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_TRADE") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static int _step;
        private static double _start = -1, _at, _nextLog;
        private static Settlement _town;
        private static ItemObject _good, _weapon, _oldWeapon;
        private static int _gold, _goods;
        private static CommandResult _seenResult;

        private static MobileParty Party => MobileParty.MainParty;

        private static string Menu => Campaign.Current.CurrentMenuContext?.GameMenu?.StringId;

        private static InventoryLogic Screen =>
            GameStateManager.Current?.ActiveState is InventoryState state ? state.InventoryLogic : null;

        public static void Tick()
        {
            if (!Enabled || !CoopSession.IsClientInGame || Party == null || Campaign.Current == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (_start < 0) _start = now;
            double t = now - _start;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Trade: step {_step} failed", ex);
                _step = 99;
            }
            if (_step == 99) Checks.Finish();
            if (now >= _nextLog && _step > 0 && _step < 99)
            {
                _nextLog = now + 10;
                ModLog.Info($"[Dev] Trade t={t:F0}s step {_step}: settlement {Party.CurrentSettlement?.StringId ?? "-"}, menu {Menu ?? "-"}, " +
                            $"state {GameStateManager.Current?.ActiveState?.GetType().Name}, gold {Hero.MainHero.Gold}");
            }
        }

        private static void Step(double t)
        {
            switch (_step)
            {
                case 0 when t >= 5:
                    _town = Settlement.All.Where(s => s.IsTown && !FactionManager.IsAtWarAgainstFaction(s.MapFaction, Party.MapFaction))
                        .OrderBy(s => s.GatePosition.DistanceSquared(Party.Position)).First();
                    ModLog.Info($"[Dev] Trade: go to {_town.StringId} ({_town.Name})");
                    Party.SetMoveGoToSettlement(_town, MobileParty.NavigationType.Default, false);
                    Next(t);
                    break;
                case 1 when Party.CurrentSettlement == _town && Menu == "town" && t >= _at + 3:
                    OpenMarket(t);
                    break;
                case 1 when t >= _at + 240:
                    Fail("reach the town", $"settlement {Party.CurrentSettlement?.StringId ?? "-"}, menu {Menu ?? "-"}");
                    _step = 99;
                    break;

                // 1. Buy goods and a weapon, equipped at once.
                case 2 when Screen != null && t >= _at + 2:
                {
                    InventoryLogic logic = Screen;
                    Remember();
                    var stock = logic.GetElementsInRoster(InventoryLogic.InventorySide.OtherInventory);
                    ItemRosterElement good = stock.Where(e => e.EquipmentElement.Item.IsTradeGood && e.Amount >= 5 && e.EquipmentElement.ItemModifier == null)
                        .OrderBy(e => logic.GetItemPrice(e.EquipmentElement, true)).First();
                    ItemRosterElement weapon = stock.Where(e => e.EquipmentElement.Item.ItemType == ItemObject.ItemTypeEnum.OneHandedWeapon)
                        .OrderBy(e => logic.GetItemPrice(e.EquipmentElement, true)).FirstOrDefault();
                    _good = good.EquipmentElement.Item;
                    _goods = Party.ItemRoster.GetItemNumber(_good);
                    _oldWeapon = Hero.MainHero.BattleEquipment[EquipmentIndex.Weapon0].Item;
                    logic.AddTransferCommand(TransferCommand.Transfer(5, InventoryLogic.InventorySide.OtherInventory, InventoryLogic.InventorySide.PlayerInventory,
                        good, EquipmentIndex.None, EquipmentIndex.None, CharacterObject.PlayerCharacter));
                    if (weapon.EquipmentElement.Item != null)
                    {
                        _weapon = weapon.EquipmentElement.Item;
                        logic.AddTransferCommand(TransferCommand.Transfer(1, InventoryLogic.InventorySide.OtherInventory, InventoryLogic.InventorySide.BattleEquipment,
                            weapon, EquipmentIndex.None, EquipmentIndex.Weapon0, CharacterObject.PlayerCharacter));
                    }
                    ModLog.Info($"[Dev] Trade: buy 5 {_good.StringId} and {_weapon?.StringId ?? "no weapon"} into Weapon0 (was {_oldWeapon?.StringId ?? "empty"}), " +
                                $"screen total {logic.TotalAmount}, gold {_gold}");
                    Next(t);
                    break;
                }
                case 3 when t >= _at + 2:
                    InventoryScreenHelper.CloseScreen(fromCancel: false);
                    Next(t);
                    break;
                case 4 when Applied(t):
                    Check("bought: gold", GoldIs(_gold - _seenResult.Total), $"{Hero.MainHero.Gold} vs {_gold} - {_seenResult.Total}, daily {_daily}");
                    Check("bought: goods", Party.ItemRoster.GetItemNumber(_good) == _goods + 5, $"{Party.ItemRoster.GetItemNumber(_good)} vs {_goods} + 5");
                    if (_weapon != null)
                    {
                        Check("bought: weapon equipped", Hero.MainHero.BattleEquipment[EquipmentIndex.Weapon0].Item == _weapon,
                              $"{Hero.MainHero.BattleEquipment[EquipmentIndex.Weapon0].Item?.StringId}");
                        if (_oldWeapon != null)
                        {
                            Check("bought: old weapon in the inventory", Party.ItemRoster.GetItemNumber(_oldWeapon) >= 1, _oldWeapon.StringId);
                        }
                    }
                    OpenMarket(t);
                    break;

                // 2. Sell two back.
                case 2 + 10 when Screen != null && t >= _at + 2:
                    Remember();
                    Screen.AddTransferCommand(TransferCommand.Transfer(2, InventoryLogic.InventorySide.PlayerInventory, InventoryLogic.InventorySide.OtherInventory,
                        new ItemRosterElement(_good, 2), EquipmentIndex.None, EquipmentIndex.None, CharacterObject.PlayerCharacter));
                    ModLog.Info($"[Dev] Trade: sell 2 {_good.StringId}, screen total {Screen.TotalAmount}");
                    Next(t);
                    break;
                case 3 + 10 when t >= _at + 2:
                    InventoryScreenHelper.CloseScreen(fromCancel: false);
                    Next(t);
                    break;
                case 4 + 10 when Applied(t):
                    Check("sold: gold", GoldIs(_gold - _seenResult.Total) && _seenResult.Total < 0, $"{Hero.MainHero.Gold} vs {_gold} - {_seenResult.Total}, daily {_daily}");
                    Check("sold: goods", Party.ItemRoster.GetItemNumber(_good) == _goods - 2, $"{Party.ItemRoster.GetItemNumber(_good)} vs {_goods} - 2");
                    OpenMarket(t);
                    break;

                // 3. Buy, then cancel: nothing changes.
                case 2 + 20 when Screen != null && t >= _at + 2:
                {
                    Remember();
                    ItemRosterElement good = Screen.GetElementsInRoster(InventoryLogic.InventorySide.OtherInventory)
                        .First(e => e.EquipmentElement.Item == _good);
                    Screen.AddTransferCommand(TransferCommand.Transfer(1, InventoryLogic.InventorySide.OtherInventory, InventoryLogic.InventorySide.PlayerInventory,
                        good, EquipmentIndex.None, EquipmentIndex.None, CharacterObject.PlayerCharacter));
                    ModLog.Info($"[Dev] Trade: buy 1 {_good.StringId} and cancel");
                    Next(t);
                    break;
                }
                case 3 + 20 when t >= _at + 2:
                    InventoryScreenHelper.CloseScreen(fromCancel: true);
                    Next(t);
                    break;
                case 4 + 20 when t >= _at + 5:
                    Check("cancelled: gold", GoldIs(_gold), $"{Hero.MainHero.Gold} vs {_gold}, daily {_daily}");
                    Check("cancelled: goods", Party.ItemRoster.GetItemNumber(_good) == _goods, $"{Party.ItemRoster.GetItemNumber(_good)} vs {_goods}");
                    Check("cancelled: no command", ClientInventory.LastResult == _seenResult, "a command was sent");
                    Remember();
                    InventoryScreenHelper.OpenScreenAsInventory();
                    Next(t);
                    break;

                // 4. Discard one in the party inventory.
                case 5 + 20 when Screen != null && t >= _at + 2:
                    Screen.AddTransferCommand(TransferCommand.Transfer(1, InventoryLogic.InventorySide.PlayerInventory, InventoryLogic.InventorySide.OtherInventory,
                        new ItemRosterElement(_good, 1), EquipmentIndex.None, EquipmentIndex.None, CharacterObject.PlayerCharacter));
                    ModLog.Info($"[Dev] Trade: discard 1 {_good.StringId}");
                    Next(t);
                    break;
                case 6 + 20 when t >= _at + 2:
                    InventoryScreenHelper.CloseScreen(fromCancel: false);
                    Next(t);
                    break;
                case 7 + 20 when Applied(t):
                    Check("discarded: goods", Party.ItemRoster.GetItemNumber(_good) == _goods - 1, $"{Party.ItemRoster.GetItemNumber(_good)} vs {_goods} - 1");
                    Check("discarded: gold", GoldIs(_gold), $"{Hero.MainHero.Gold} vs {_gold}, daily {_daily}");
                    _step = 40;
                    _at = t;
                    break;

                // 5. Recruit volunteers through the recruitment screen's own Done.
                case 40 when t >= _at + 2:
                {
                    var context = Campaign.Current.CurrentMenuContext;
                    GameMenuOption option = context.GameMenu.MenuOptions.First(o => o.IdString == "recruit_volunteers");
                    Remember();
                    _recruitResult = ClientRecruitment.LastResult;
                    _troopsBefore = Party.MemberRoster.TotalManCount;
                    var screen = new RecruitmentVM();
                    int budget = Hero.MainHero.Gold;
                    _hired.Clear();
                    foreach (RecruitVolunteerTroopVM troop in screen.VolunteerList.SelectMany(v => v.Troops)
                                 .Where(x => x.CanBeRecruited && x.PlayerHasEnoughRelation && x.Character != null)
                                 .OrderBy(x => x.Cost).Take(2).ToList())
                    {
                        if (troop.Cost > budget) break;
                        budget -= troop.Cost;
                        _hired.Add((troop.Owner.OwnerHero, troop.Index));
                        troop.ExecuteRecruit();
                    }
                    ModLog.Info($"[Dev] Trade: recruit option enabled {option.IsEnabled}; hire {_hired.Count} " +
                                $"({string.Join(", ", screen.TroopsInCart.Select(x => $"{x.Character.StringId} for {x.Cost}"))})");
                    if (_hired.Count == 0)
                    {
                        Fail("recruit", "no volunteer to hire");
                        _step = 50;
                    }
                    else
                    {
                        screen.ExecuteDone();
                        Next(t);
                    }
                    // No OnFinalize: this screen has no view (its input keys were never set).
                    break;
                }
                case 41 when ClientRecruitment.LastResult != _recruitResult && t >= _at + 3:
                {
                    CommandResult result = ClientRecruitment.LastResult;
                    Check("recruited: applied", result.Applied, result.Error);
                    Check("recruited: gold", GoldIs(_gold - result.Total) && result.Total > 0, $"{Hero.MainHero.Gold} vs {_gold} - {result.Total}, daily {_daily}");
                    Check("recruited: troops", result.Count > 0 && Party.MemberRoster.TotalManCount == _troopsBefore + result.Count,
                          $"{Party.MemberRoster.TotalManCount} vs {_troopsBefore} + {result.Count} of {_hired.Count}; {result.Error}");
                    Check("recruited: slots emptied", _hired.Count(h => h.Notable.VolunteerTypes[h.Index] == null) >= result.Count,
                          string.Join(", ", _hired.Select(h => $"{h.Notable.StringId}[{h.Index}]={h.Notable.VolunteerTypes[h.Index]?.StringId ?? "-"}")));
                    _gold = Hero.MainHero.Gold;
                    _step = 50;
                    _at = t;
                    break;
                }
                case 41 when t >= _at + 30:
                    Fail("recruit", "no answer from the host within 30 s");
                    _step = 50;
                    _at = t;
                    break;

                // 5. Leave the town, meet a caravan, trade with it, say goodbye.
                case 30 when t >= _at + 2:
                {
                    var context = Campaign.Current.CurrentMenuContext;
                    ModLog.Info("[Dev] Trade: leave the town");
                    context?.GameMenu.MenuOptions.First(o => o.IdString == "town_leave").RunConsequence(context);
                    Next(t);
                    break;
                }
                case 31 when Party.CurrentSettlement == null && Menu == null && t >= _at + 2:
                    _caravan = MobileParty.All
                        .Where(p => p.IsCaravan && p.IsActive && p.CurrentSettlement == null && p.MapEvent == null &&
                                    !Tried.Contains(p) && !FactionManager.IsAtWarAgainstFaction(p.MapFaction, Party.MapFaction))
                        .OrderBy(p => p.Position.DistanceSquared(Party.Position)).FirstOrDefault();
                    if (_caravan == null)
                    {
                        Fail("find a caravan", "none");
                        _step = 99;
                        break;
                    }
                    Tried.Add(_caravan);
                    ModLog.Info($"[Dev] Trade: engage {_caravan.StringId} ({_caravan.Name}), {Math.Sqrt(_caravan.Position.DistanceSquared(Party.Position)):F1} away");
                    Party.SetMoveEngageParty(_caravan, MobileParty.NavigationType.Default);
                    Next(t);
                    break;
                case 32 when ClientEncounters.Meeting != null && Campaign.Current.ConversationManager.IsConversationInProgress && t >= _at + 1:
                    Check("met the caravan", ClientEncounters.Meeting == _caravan, ClientEncounters.Meeting.StringId);
                    // The game's caravan AI once sold a remote player's "overweight" goods on leaving a town.
                    // Gold may only drop: on the way to the caravan a day can pass and wages be paid.
                    Check("left the town: nothing sold", Hero.MainHero.Gold <= _gold && Party.ItemRoster.GetItemNumber(_good) == _goods,
                          $"gold {Hero.MainHero.Gold} vs {_gold}, {_good.StringId} {Party.ItemRoster.GetItemNumber(_good)} vs {_goods}");
                    ModLog.Info($"[Dev] Trade: talking; options {Options()}");
                    Next(t);
                    break;
                case 32 when t >= _at + 40 && Tried.Count < 6:
                    // Some caravans are faster than the player: a chase that takes long is hopeless.
                    ModLog.Info($"[Dev] Trade: {_caravan.StringId} is still {Math.Sqrt(_caravan.Position.DistanceSquared(Party.Position)):F1} away; trying another");
                    _step = 31;
                    _at = t;
                    break;
                case 32 when t >= _at + 180:
                    Fail("meet the caravan", $"no meeting after {t - _at:F0}s, {Math.Sqrt(_caravan.Position.DistanceSquared(Party.Position)):F1} away");
                    _step = 99;
                    break;
                case 33 when ClientEncounters.Meeting == null && _caravanRetries < 2:
                    // The host ended the meeting before anything was said (someone attacked the caravan):
                    // try the nearest other caravan.
                    _caravanRetries++;
                    ModLog.Info($"[Dev] Trade: the meeting with {_caravan.StringId} ended early; looking for another caravan");
                    _step = 31;
                    _at = t;
                    break;
                case 33 when t >= _at + 2 && Say("caravan_buy_products"):
                    Next(t);
                    break;
                case 34 when Screen != null && t >= _at + 2:
                {
                    Remember();
                    InventoryLogic logic = Screen;
                    ItemRosterElement cheapest = logic.GetElementsInRoster(InventoryLogic.InventorySide.OtherInventory)
                        .Where(e => e.Amount > 0 && !e.EquipmentElement.Item.IsFood && logic.GetItemPrice(e.EquipmentElement, true) <= Hero.MainHero.Gold)
                        .OrderBy(e => logic.GetItemPrice(e.EquipmentElement, true)).First();
                    _caravanItem = cheapest.EquipmentElement.Item;
                    _caravanItems = Party.ItemRoster.GetItemNumber(_caravanItem);
                    logic.AddTransferCommand(TransferCommand.Transfer(1, InventoryLogic.InventorySide.OtherInventory, InventoryLogic.InventorySide.PlayerInventory,
                        cheapest, EquipmentIndex.None, EquipmentIndex.None, CharacterObject.PlayerCharacter));
                    ModLog.Info($"[Dev] Trade: buy 1 {_caravanItem.StringId} from the caravan, screen total {logic.TotalAmount}");
                    Next(t);
                    break;
                }
                case 35 when t >= _at + 2:
                    InventoryScreenHelper.CloseScreen(fromCancel: false);
                    Next(t);
                    break;
                case 36 when Applied(t):
                    Check("caravan: gold", GoldIs(_gold - _seenResult.Total), $"{Hero.MainHero.Gold} vs {_gold} - {_seenResult.Total}, daily {_daily}");
                    Check("caravan: item", Party.ItemRoster.GetItemNumber(_caravanItem) == _caravanItems + 1,
                          $"{Party.ItemRoster.GetItemNumber(_caravanItem)} vs {_caravanItems} + 1");
                    ModLog.Info($"[Dev] Trade: options after trading {Options()}");
                    Next(t);
                    break;
                case 37 when t >= _at + 1 && Say("caravan_talk_leave"):
                    Next(t);
                    break;
                case 38 when ClientEncounters.Meeting == null && t >= _at + 3:
                    Check("meeting over", !Campaign.Current.ConversationManager.IsConversationInProgress && PlayerEncounter.Current == null, "conversation or encounter still open");
                    _step = 60;
                    _at = t;
                    break;

                // 6. Wait in the town and stop waiting (M2.5d).
                case 50 when t >= _at + 2:
                    Choose("town_wait");
                    Next(t);
                    break;
                case 51 when t >= _at + 2:
                    Check("waiting: wait menu", Menu == "town_wait_menus" && Party.CurrentSettlement == _town, $"menu {Menu ?? "-"}, settlement {Party.CurrentSettlement?.StringId ?? "-"}");
                    Choose("wait_leave");
                    Next(t);
                    break;
                case 52 when t >= _at + 2:
                    Check("waiting: back in the town menu", Menu == "town" && Party.CurrentSettlement == _town, $"menu {Menu ?? "-"}");
                    _step = 30;
                    _at = t;
                    break;

                // 7. The nearest castle: its menu, or its gate menu when the party may not enter (M2.5d).
                case 60 when t >= _at + 2:
                    _castle = Settlement.All.Where(s => s.IsCastle).OrderBy(s => s.GatePosition.DistanceSquared(Party.Position)).First();
                    ModLog.Info($"[Dev] Trade: go to {_castle.StringId} ({_castle.Name}), {Math.Sqrt(_castle.GatePosition.DistanceSquared(Party.Position)):F1} away");
                    Party.SetMoveGoToSettlement(_castle, MobileParty.NavigationType.Default, false);
                    Next(t);
                    break;
                case 61 when (Menu == "castle" || Menu == "castle_outside") && t >= _at + 2:
                    Check("castle: menu", Menu == "castle" ? Party.CurrentSettlement == _castle : ClientEncounters.Gate == _castle && Party.CurrentSettlement == null,
                          $"menu {Menu}, settlement {Party.CurrentSettlement?.StringId ?? "-"}, gate {ClientEncounters.Gate?.StringId ?? "-"}");
                    ModLog.Info($"[Dev] Trade: at {_castle.StringId}: {(Menu == "castle" ? "entered" : "kept at the gate")}; options " +
                                string.Join(", ", Campaign.Current.CurrentMenuContext.GameMenu.MenuOptions.Select(o => $"{o.IdString}{(o.IsEnabled ? "" : "(off)")}")));
                    Choose(Menu == "castle" ? "leave" : "town_outside_leave");
                    Next(t);
                    break;
                case 61 when t >= _at + 240:
                    Fail("castle: menu", $"no castle menu after {t - _at:F0}s, menu {Menu ?? "-"}, {Math.Sqrt(_castle.GatePosition.DistanceSquared(Party.Position)):F1} away");
                    _step = 98;
                    break;
                case 62 when t >= _at + 3:
                    Check("castle: left", Menu == null && PlayerEncounter.Current == null && Party.CurrentSettlement == null && ClientEncounters.Gate == null,
                          $"menu {Menu ?? "-"}, settlement {Party.CurrentSettlement?.StringId ?? "-"}");
                    _step = 98;
                    break;
                case 98:
                    _step = 99;
                    break;
                case 38 when t >= _at + 30:
                    Fail("meeting over", "the meeting is still on");
                    _step = 99;
                    break;
            }
        }

        private static Settlement _castle;

        /// <summary>Runs a menu option's consequence, as clicking it does.</summary>
        private static void Choose(string option)
        {
            var context = Campaign.Current.CurrentMenuContext;
            GameMenuOption chosen = context?.GameMenu.MenuOptions.FirstOrDefault(o => o.IdString == option);
            ModLog.Info($"[Dev] Trade: choose {option} in {Menu ?? "-"}{(chosen == null ? " (not there)" : chosen.IsEnabled ? "" : " (disabled)")}");
            chosen?.RunConsequence(context);
        }

        private static CommandResult _recruitResult;
        private static int _troopsBefore;
        private static readonly System.Collections.Generic.List<(Hero Notable, int Index)> _hired = new System.Collections.Generic.List<(Hero, int)>();

        private static MobileParty _caravan;
        private static readonly System.Collections.Generic.HashSet<MobileParty> Tried = new System.Collections.Generic.HashSet<MobileParty>();
        private static int _caravanRetries;
        private static ItemObject _caravanItem;
        private static int _caravanItems;
        private static double _nextContinue;

        private static string Options() =>
            string.Join(", ", Campaign.Current.ConversationManager.CurOptions?.Select(o => $"{o.Id}{(o.IsClickable ? "" : "(off)")}") ?? Enumerable.Empty<string>());

        /// <summary>Chooses the player line once it is offered (clicking through the partner's lines meanwhile).</summary>
        private static bool Say(string id)
        {
            ConversationManager conversation = Campaign.Current.ConversationManager;
            if (!conversation.IsConversationInProgress) return false;
            if (conversation.CurOptions.Any(o => o.Id == id))
            {
                ModLog.Info($"[Dev] Trade: say {id} (options {Options()})");
                conversation.DoOption(id);
                return true;
            }
            if (Clock.Elapsed.TotalSeconds >= _nextContinue && conversation.CurOptions.Count <= 1)
            {
                _nextContinue = Clock.Elapsed.TotalSeconds + 1;
                ModLog.Info($"[Dev] Trade: continue (options {Options()})");
                conversation.ContinueConversation();
            }
            return false;
        }

        private static void Next(double t)
        {
            _step++;
            _at = t;
        }

        private static void OpenMarket(double t)
        {
            var context = Campaign.Current.CurrentMenuContext;
            GameMenuOption trade = context.GameMenu.MenuOptions.First(o => o.IdString == "trade");
            ModLog.Info($"[Dev] Trade: open the market of {Party.CurrentSettlement.StringId}, option enabled {trade.IsEnabled}");
            trade.RunConsequence(context);
            _step = _step == 1 ? 2 : (_step / 10 + 1) * 10 + 2;
            _at = t;
        }

        /// <summary>
        /// The world runs on during a trade: once a day (20 s at fast time) wages are paid. Exactly one such
        /// payment may fall between Remember and the check.
        /// </summary>
        private static bool GoldIs(int expected) => Hero.MainHero.Gold == expected || Hero.MainHero.Gold == expected + _daily;

        private static int _daily;

        private static void Remember()
        {
            _gold = Hero.MainHero.Gold;
            _daily = TaleWorlds.Library.MathF.Round(Campaign.Current.Models.ClanFinanceModel.CalculateClanGoldChange(Clan.PlayerClan).ResultNumber);
            if (_good != null) _goods = Party.ItemRoster.GetItemNumber(_good);
            _seenResult = ClientInventory.LastResult;
        }

        /// <summary>The host answered and its changes had time to arrive.</summary>
        private static int _retries;

        private static bool Applied(double t)
        {
            CommandResult result = ClientInventory.LastResult;
            if (result == null || result == _seenResult)
            {
                if (t >= _at + 30)
                {
                    Fail("host answer", "no result within 30 s");
                    _step = 99;
                }
                return false;
            }
            if (t < _at + 3) return false;
            if (!result.Applied && _step == 4 && result.Error.EndsWith(HostInventory.Gone) && _retries++ < 3)
            {
                // Somebody else was faster, as may happen to a player: look at the market again.
                ModLog.Info("[Dev] Trade: sold out meanwhile, once more: " + result.Error);
                Check("sold out: nothing exchanged", GoldIs(_gold) && Party.ItemRoster.GetItemNumber(_good) == _goods, $"{Hero.MainHero.Gold} vs {_gold}");
                _seenResult = result;
                _step = 1;
                _at = t;
                return false;
            }
            if (!result.Applied)
            {
                Fail("host applied", result.Error);
                _step = 99;
                return false;
            }
            _seenResult = result;
            return true;
        }

        private static readonly DevChecks Checks = new DevChecks("Trade");

        private static void Check(string what, bool ok, string details) => Checks.Check(what, ok, details);

        private static void Fail(string what, string details) => Check(what, false, details);
    }
}

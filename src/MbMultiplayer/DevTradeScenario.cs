using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Session;
using MbMultiplayer.Trade;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Inventory;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;

namespace MbMultiplayer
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
        private static int _gold, _goods, _passed, _failed;
        private static InventoryResult _seenResult;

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
                    Check("bought: gold", Hero.MainHero.Gold == _gold - _seenResult.Total, $"{Hero.MainHero.Gold} vs {_gold} - {_seenResult.Total}");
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
                    Check("sold: gold", Hero.MainHero.Gold == _gold - _seenResult.Total && _seenResult.Total < 0, $"{Hero.MainHero.Gold} vs {_gold} - {_seenResult.Total}");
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
                    Check("cancelled: gold", Hero.MainHero.Gold == _gold, $"{Hero.MainHero.Gold} vs {_gold}");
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
                    Check("discarded: gold", Hero.MainHero.Gold == _gold, $"{Hero.MainHero.Gold} vs {_gold}");
                    ModLog.Info($"[Dev] Trade: finished, {_passed} checks passed, {_failed} failed; state channel: {CoopSession.ClientStateStats}");
                    _step = 99;
                    break;
            }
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

        private static void Remember()
        {
            _gold = Hero.MainHero.Gold;
            if (_good != null) _goods = Party.ItemRoster.GetItemNumber(_good);
            _seenResult = ClientInventory.LastResult;
        }

        /// <summary>The host answered and its changes had time to arrive.</summary>
        private static bool Applied(double t)
        {
            InventoryResult result = ClientInventory.LastResult;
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
            if (!result.Applied)
            {
                Fail("host applied", result.Error);
                _step = 99;
                return false;
            }
            _seenResult = result;
            return true;
        }

        private static void Check(string what, bool ok, string details)
        {
            if (ok) _passed++;
            else _failed++;
            ModLog.Info($"[Dev] Trade CHECK {(ok ? "PASS" : "FAIL")}: {what} ({details})");
        }

        private static void Fail(string what, string details) => Check(what, false, details);
    }
}

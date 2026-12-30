using MbMultiplayer.Diagnostics;
using HarmonyLib;
using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.ComponentInterfaces;
using TaleWorlds.CampaignSystem.Inventory;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Localization;
using TaleWorlds.ObjectSystem;

namespace MbMultiplayer.Trade
{
    /// <summary>
    /// Host side of inventory screens (M2.5b): replays what a remote player did in their inventory
    /// screen through the game's own InventoryLogic, run as that player (PlayerContext). Prices,
    /// the checks of each move, payment, Trade XP and perks are therefore exactly the game's; the
    /// result reaches the client through replication.
    ///
    /// The logic takes the other side of a trade from the player's encounter (Settlement.CurrentSettlement,
    /// PlayerEncounter), which on the host is the host's own. While replaying, <see cref="Current"/>
    /// supplies the remote player's instead (InventoryPatches).
    /// </summary>
    [UsesGameApi]
    internal static class HostInventory
    {
        internal sealed class Replay
        {
            public Hero Player;
            public SettlementComponent Settlement;
            public MobileParty Party;
        }

        /// <summary>The replay in progress, or null.</summary>
        public static Replay Current { get; private set; }

        private static readonly Func<IMarketData> PlayerMarketData =
            GameApi.Delegate<Func<IMarketData>>(GameApi.Method(typeof(InventoryScreenHelper), "GetCurrentMarketDataForPlayer"));

        private static readonly MethodInfo ItemIsThere = GameApi.Method(typeof(InventoryLogic), "DoesTransferItemExist");

        /// <summary>Ends the refusal of an exchange whose goods somebody else has taken meanwhile.</summary>
        public const string Gone = "no longer there; nothing was exchanged";

        private const int MaxAmount = 100000;

        public static CommandResult Apply(RemotePlayer player, InventoryCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.InventoryCommand, Sequence = command.Sequence };
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            string error = party == null || party.LeaderHero != hero ? "the player leads no party"
                : party.MapEvent != null ? "the party is in a battle"
                : command.Transfers.Count == 0 ? "nothing to do"
                : null;

            SettlementComponent settlement = null;
            MobileParty trader = null;
            if (error == null)
            {
                switch (command.Kind)
                {
                    case InventoryKind.Party:
                        break;
                    case InventoryKind.SettlementTrade:
                        error = CheckSettlementTrade(hero, party, command.TargetId, out settlement);
                        break;
                    case InventoryKind.PartyTrade:
                        error = CheckPartyTrade(party, command.TargetId, out trader);
                        break;
                    default:
                        error = $"{command.Kind} is not supported yet";
                        break;
                }
            }

            List<TransferCommand> transfers = null;
            if (error == null) error = Resolve(party, command.Transfers, out transfers);
            if (error == null) error = Run(hero, party, settlement, trader, command, transfers, out result.Total);

            result.Applied = error == null;
            if (result.Applied) result.Count = command.Transfers.Count;
            result.Error = error ?? "";
            if (result.Applied) CollectTouched(hero, party, settlement, trader, touched);
            return result;
        }

        /// <summary>Trade with a party is possible only during a meeting with it (Session.RemoteMeetings).</summary>
        private static string CheckPartyTrade(MobileParty party, string targetId, out MobileParty trader)
        {
            trader = RemoteMeetings.TargetOf(party);
            if (trader == null || trader.StringId != targetId) return $"the party is not meeting {targetId}";
            if (!trader.IsCaravan) return "not a caravan";
            return null;
        }

        private static string CheckSettlementTrade(Hero hero, MobileParty party, string targetId, out SettlementComponent component)
        {
            component = null;
            Settlement settlement = party.CurrentSettlement;
            if (settlement == null) return "the party is not in a settlement";
            if (settlement.StringId != targetId) return $"the party is in {settlement.StringId}";
            if (!settlement.IsTown && !settlement.IsVillage) return "no market here";

            bool allowed;
            TextObject reason;
            PlayerContext.Scope scope = PlayerContext.Enter(hero);
            try
            {
                allowed = Campaign.Current.Models.SettlementAccessModel.CanMainHeroDoSettlementAction(
                    settlement, SettlementAccessModel.SettlementAction.Trade, out _, out reason);
            }
            finally
            {
                PlayerContext.Exit(scope);
            }
            if (!allowed) return "trade is not allowed here: " + reason;
            component = settlement.SettlementComponent;
            return null;
        }

        /// <summary>The game's transfer commands; every item, modifier and hero must exist and belong here.</summary>
        private static string Resolve(MobileParty party, List<ItemTransfer> wire, out List<TransferCommand> transfers)
        {
            transfers = new List<TransferCommand>(wire.Count);
            foreach (ItemTransfer t in wire)
            {
                if (t.Amount <= 0 || t.Amount > MaxAmount) return $"bad amount in {t}";
                if (!ValidSide(t.FromSide) || !ValidSide(t.ToSide)) return $"bad side in {t}";

                ItemObject item = MBObjectManager.Instance.GetObject<ItemObject>(t.ItemId);
                if (item == null) return $"unknown item {t.ItemId}";
                ItemModifier modifier = null;
                if (t.ModifierId.Length > 0)
                {
                    modifier = MBObjectManager.Instance.GetObject<ItemModifier>(t.ModifierId);
                    if (modifier == null) return $"unknown item modifier {t.ModifierId}";
                }

                var from = (InventoryLogic.InventorySide)t.FromSide;
                var to = (InventoryLogic.InventorySide)t.ToSide;
                CharacterObject character = null;
                if (InventoryLogic.IsEquipmentSide(from) || InventoryLogic.IsEquipmentSide(to))
                {
                    // Only the equipment of heroes in the player's own party.
                    character = party.MemberRoster.GetTroopRoster()
                        .Select(e => e.Character)
                        .FirstOrDefault(c => c != null && c.IsHero && c.StringId == t.CharacterId);
                    if (character == null) return $"{t.CharacterId} is not a hero of the party";
                    if (InventoryLogic.IsEquipmentSide(from) && !ValidSlot(t.FromEquipmentIndex)) return $"bad slot in {t}";
                    if (InventoryLogic.IsEquipmentSide(to) && !ValidSlot(t.ToEquipmentIndex)) return $"bad slot in {t}";
                }

                var element = new ItemRosterElement(new EquipmentElement(item, modifier, null, t.IsQuestItem), Math.Max(t.ElementAmount, 1));
                transfers.Add(TransferCommand.Transfer(t.Amount, from, to, element,
                    (EquipmentIndex)t.FromEquipmentIndex, (EquipmentIndex)t.ToEquipmentIndex, character));
            }
            return null;
        }

        private static bool ValidSide(sbyte side) =>
            side >= (sbyte)InventoryLogic.InventorySide.OtherInventory && side <= (sbyte)InventoryLogic.InventorySide.StealthEquipment;

        private static bool ValidSlot(sbyte slot) => slot >= (sbyte)EquipmentIndex.WeaponItemBeginSlot && slot < (sbyte)EquipmentIndex.NumEquipmentSetSlots;

        private static string Run(Hero hero, MobileParty party, SettlementComponent settlement, MobileParty trader, InventoryCommand command,
                                  List<TransferCommand> transfers, out int total)
        {
            total = 0;
            bool trading = command.Kind != InventoryKind.Party;
            InventoryLogic logic = null;
            PlayerContext.Scope scope = PlayerContext.Enter(hero);
            Current = new Replay { Player = hero, Settlement = settlement, Party = trader };
            try
            {
                // As InventoryScreenHelper.OpenScreenAsTrade, OpenTradeWithCaravanOrAlleyParty and
                // OpenInventoryPresentation do for the main party.
                PartyBase other = settlement?.Owner ?? trader?.Party;
                logic = new InventoryLogic(other);
                logic.TotalAmountChange = _ => { };
                logic.DonationXpChange = () => { };
                ItemRoster left = other != null ? other.ItemRoster : new ItemRoster();
                logic.Initialize(left, party.ItemRoster, party.MemberRoster, trading, isSpecialActionsPermitted: true,
                                 hero.CharacterObject, InventoryScreenHelper.InventoryCategoryType.None, PlayerMarketData(), useBasePrices: false,
                                 trading ? InventoryScreenHelper.InventoryMode.Trade : InventoryScreenHelper.InventoryMode.Default);
                if (settlement != null) logic.SetInventoryListener(new SettlementListener(settlement));
                else if (trader != null) logic.SetInventoryListener(new CaravanListener(trader));

                foreach (TransferCommand transfer in transfers)
                {
                    // The logic would skip it without a word: the world went on while the player's screen was open.
                    if (!(bool)ItemIsThere.Invoke(logic, new object[] { transfer }))
                    {
                        logic.Reset(fromCancel: true);
                        ItemRosterElement wanted = transfer.ElementToTransfer;
                        return $"{transfer.Amount} × {wanted.EquipmentElement.GetModifiedItemName()} {Gone}";
                    }
                    logic.AddTransferCommand(transfer);
                }
                if (command.AcceptTraderOffer) logic.SetPlayerAcceptTraderOffer();
                total = logic.TotalAmount;

                // DoneLogic would refuse too, but with a message on the host's screen.
                if (trading && hero.Gold - total < 0)
                {
                    logic.Reset(fromCancel: true);
                    return $"not enough gold ({hero.Gold}, needs {total})";
                }
                if (!logic.DoneLogic())
                {
                    logic.Reset(fromCancel: true);
                    return "the game refused the exchange";
                }
                return null;
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Trade] Replaying {command} for {hero.StringId} failed", ex);
                try
                {
                    logic?.Reset(fromCancel: true);
                }
                catch (Exception resetError)
                {
                    ModLog.Error("[Trade] Could not undo the failed exchange", resetError);
                }
                return "error: " + ex.Message;
            }
            finally
            {
                Current = null;
                PlayerContext.Exit(scope);
            }
        }

        /// <summary>Everything an exchange may change, to be sent to clients right away.</summary>
        private static void CollectTouched(Hero hero, MobileParty party, SettlementComponent settlement, MobileParty trader, List<object> touched)
        {
            touched.Add(hero);
            touched.Add(hero.HeroDeveloper);
            touched.Add(party);
            touched.Add(party.ItemRoster);
            touched.Add(party.MemberRoster);
            foreach (TroopRosterElement e in party.MemberRoster.GetTroopRoster())
            {
                if (e.Character == null || !e.Character.IsHero) continue;
                touched.Add(e.Character.FirstBattleEquipment);
                touched.Add(e.Character.FirstCivilianEquipment);
                touched.Add(e.Character.FirstStealthEquipment);
            }
            if (settlement != null)
            {
                touched.Add(settlement);
                touched.Add(settlement.Owner.ItemRoster);
                if (settlement is Town town) touched.Add(town.MarketData);
            }
            if (trader != null)
            {
                touched.Add(trader);
                touched.Add(trader.ItemRoster);
                if (trader.LeaderHero != null) touched.Add(trader.LeaderHero);
            }
        }

        /// <summary>The game's CaravanInventoryListener (private): the caravan's trade gold.</summary>
        private sealed class CaravanListener : InventoryListener
        {
            private readonly MobileParty _caravan;

            public CaravanListener(MobileParty caravan) => _caravan = caravan;

            public override int GetGold() => _caravan.PartyTradeGold;

            public override TextObject GetTraderName() => _caravan.LeaderHero?.Name ?? _caravan.Name;

            public override void SetGold(int gold) => _caravan.PartyTradeGold = gold;

            public override PartyBase GetOppositeParty() => _caravan.Party;

            public override void OnTransaction() => throw new NotImplementedException();
        }

        /// <summary>The game's MerchantInventoryListener (private): the settlement's gold pays for what the player sells.</summary>
        private sealed class SettlementListener : InventoryListener
        {
            private readonly SettlementComponent _settlement;

            public SettlementListener(SettlementComponent settlement) => _settlement = settlement;

            public override int GetGold() => _settlement.Gold;

            public override TextObject GetTraderName() => _settlement.Owner.Name;

            public override void SetGold(int gold) => _settlement.ChangeGold(gold - _settlement.Gold);

            public override PartyBase GetOppositeParty() => _settlement.Owner;

            public override void OnTransaction() => throw new NotImplementedException();
        }
    }
}

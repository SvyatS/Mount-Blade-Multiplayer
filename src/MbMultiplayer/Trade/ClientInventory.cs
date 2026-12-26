using MbMultiplayer.Diagnostics;
using HarmonyLib;
using Helpers;
using MbMultiplayer.Core.Commands;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Inventory;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Trade
{
    /// <summary>
    /// Client side of inventory screens (M2.5b). The screen works as in single player — on the real
    /// rosters, so prices move as the player buys and weights are right — while the client records
    /// every move (TransferCommand). On Done the client puts its world back exactly as it was and
    /// sends the moves to the host, which replays them (HostInventory); the result comes back
    /// through replication.
    ///
    /// "Exactly" matters: replication addresses containers by identity, and a roster that grows gets
    /// a new element array. So the rosters get their original arrays back, with the original contents,
    /// as do the town's market data and the heroes' equipment (changed in place). While the screen is
    /// open the client holds back replicated state (CoopSession), so nothing else touches them.
    /// </summary>
    [UsesGameApi]
    internal static class ClientInventory
    {
        private sealed class Session
        {
            public InventoryKind? Kind;
            public string TargetId = "";
            public readonly List<TransferCommand> Transfers = new List<TransferCommand>();
            public readonly List<RosterState> Rosters = new List<RosterState>();
            public MarketState Market;
            public readonly List<(Equipment Live, Equipment Saved)> Equipment = new List<(Equipment, Equipment)>();

            public void Restore()
            {
                foreach (RosterState r in Rosters) r.Restore();
                Market?.Restore();
                foreach ((Equipment live, Equipment saved) in Equipment) live.FillFrom(saved);
            }
        }

        private static readonly FieldInfo RosterData = GameApi.Field(typeof(ItemRoster), "_data");
        private static readonly FieldInfo RosterCount = GameApi.Field(typeof(ItemRoster), "_count");
        private static readonly MethodInfo RosterStats = GameApi.Method(typeof(ItemRoster), "CalculateCachedStats");
        private static readonly FieldInfo MarketItems = GameApi.Field(typeof(TownMarketData), "_itemDict");
        private static readonly FieldInfo AcceptsOffer = GameApi.Field(typeof(InventoryLogic), "_playerAcceptsTraderOffer");

        private sealed class RosterState
        {
            private readonly ItemRoster _roster;
            private readonly ItemRosterElement[] _array;
            private readonly ItemRosterElement[] _contents;
            private readonly int _count;

            public RosterState(ItemRoster roster)
            {
                _roster = roster;
                _array = (ItemRosterElement[])RosterData.GetValue(roster);
                _contents = (ItemRosterElement[])_array?.Clone();
                _count = (int)RosterCount.GetValue(roster);
            }

            public void Restore()
            {
                if (_array != null) Array.Copy(_contents, _array, _contents.Length);
                RosterData.SetValue(_roster, _array);
                RosterCount.SetValue(_roster, _count);
                RosterStats.Invoke(_roster, null);
                _roster.UpdateVersion(); // weight caches compare versions
            }
        }

        /// <summary>A town's prices follow its stock: buying in the screen changes them.</summary>
        private sealed class MarketState
        {
            private readonly IDictionary _items;
            private readonly List<DictionaryEntry> _entries;

            public MarketState(TownMarketData market)
            {
                _items = (IDictionary)MarketItems.GetValue(market);
                // Not Cast<DictionaryEntry>(): a generic dictionary enumerates KeyValuePairs that way.
                _entries = new List<DictionaryEntry>(_items.Count);
                IDictionaryEnumerator e = _items.GetEnumerator();
                while (e.MoveNext()) _entries.Add(e.Entry);
            }

            public void Restore()
            {
                // Same dictionary object, same entries in the same order.
                _items.Clear();
                foreach (DictionaryEntry e in _entries) _items.Add(e.Key, e.Value);
            }
        }

        private static readonly ConditionalWeakTable<InventoryLogic, Session> Sessions = new ConditionalWeakTable<InventoryLogic, Session>();
        private static Action<InventoryCommand> _send;
        private static uint _sequence;

        public static void Attach(Action<InventoryCommand> send) => _send = send;

        /// <summary>True while an inventory screen of the local player is open: hold back replicated state.</summary>
        public static bool IsEditing =>
            _send != null && GameStateManager.Current?.ActiveState is InventoryState state && state.InventoryLogic != null &&
            Sessions.TryGetValue(state.InventoryLogic, out _);

        /// <summary>InventoryLogic.Initialize on the client: a screen opens; remember how the world looks.</summary>
        public static void OnInitialize(InventoryLogic logic, ItemRoster left, ItemRoster right, bool isTrading, InventoryScreenHelper.InventoryMode mode)
        {
            if (_send == null) return;
            Sessions.Remove(logic);
            var session = new Session();
            MobileParty main = MobileParty.MainParty;
            PartyBase other = logic.OtherParty;

            if (right == main.ItemRoster)
            {
                if (isTrading && other != null && other.IsSettlement && other.Settlement == main.CurrentSettlement && left == other.ItemRoster)
                {
                    session.Kind = InventoryKind.SettlementTrade;
                    session.TargetId = other.Settlement.StringId;
                    if (other.Settlement.Town != null) session.Market = new MarketState(other.Settlement.Town.MarketData);
                }
                else if (isTrading && other != null && other.IsMobile)
                {
                    session.Kind = InventoryKind.PartyTrade;
                    session.TargetId = other.MobileParty.StringId;
                }
                else if (!isTrading && other == null && mode == InventoryScreenHelper.InventoryMode.Default)
                {
                    session.Kind = InventoryKind.Party;
                }
            }

            session.Rosters.Add(new RosterState(left));
            session.Rosters.Add(new RosterState(right));
            foreach (TroopRosterElement e in logic.RightMemberRoster?.GetTroopRoster() ?? new MBList<TroopRosterElement>())
            {
                if (e.Character == null || !e.Character.IsHero) continue;
                foreach (Equipment equipment in new[] { e.Character.FirstBattleEquipment, e.Character.FirstCivilianEquipment, e.Character.FirstStealthEquipment })
                {
                    if (equipment != null) session.Equipment.Add((equipment, new Equipment(equipment)));
                }
            }
            Sessions.Add(logic, session);
            ModLog.Info($"[Trade] Screen opened: {session.Kind?.ToString() ?? $"unsupported ({mode}, trading {isTrading}, other {other?.Name})"} {session.TargetId}");
        }

        /// <summary>Every move the screen makes (InventoryLogic.ProcessTransferCommand).</summary>
        public static void OnTransfer(InventoryLogic logic, TransferCommand command)
        {
            if (Sessions.TryGetValue(logic, out Session session)) session.Transfers.Add(command);
        }

        /// <summary>The screen's Reset puts its initial state back: nothing to send any more.</summary>
        public static void OnReset(InventoryLogic logic)
        {
            if (Sessions.TryGetValue(logic, out Session session)) session.Transfers.Clear();
        }

        /// <summary>
        /// Replaces InventoryLogic.DoneLogic on a client: false keeps the screen open (as the game does
        /// when the player cannot pay); true closes it after the world was put back and the moves sent.
        /// </summary>
        public static bool Done(InventoryLogic logic)
        {
            if (logic.IsPreviewingItem) return false;
            if (!Sessions.TryGetValue(logic, out Session session))
            {
                ModLog.Error("[Trade] An inventory screen closed that was never seen opening; its changes stay local");
                return true;
            }
            if (logic.IsTrading && session.Transfers.Count > 0 && Hero.MainHero.Gold - logic.TotalAmount < 0)
            {
                MBInformationManager.AddQuickInformation(GameTexts.FindText("str_warning_you_dont_have_enough_money"));
                return false;
            }

            var command = new InventoryCommand
            {
                Sequence = ++_sequence,
                Kind = session.Kind ?? InventoryKind.Party,
                TargetId = session.TargetId,
                AcceptTraderOffer = (bool)AcceptsOffer.GetValue(logic),
                ClientTotal = logic.TotalAmount,
                Transfers = session.Transfers.Select(ToWire).ToList(),
            };
            session.Restore();
            Sessions.Remove(logic);

            if (command.Transfers.Count == 0)
            {
                ModLog.Info("[Trade] Screen closed without changes");
            }
            else if (session.Kind == null)
            {
                ModLog.Info($"[Trade] Screen closed; this kind of inventory is not available in co-op yet ({command.Transfers.Count} moves undone)");
                InformationManager.DisplayMessage(new InformationMessage("This inventory is not available in co-op yet; nothing was changed."));
            }
            else if (command.Transfers.Count > InventoryCommand.MaxTransfers)
            {
                InformationManager.DisplayMessage(new InformationMessage("Too many changes at once; nothing was changed."));
            }
            else
            {
                ModLog.Info($"[Trade] -> host: {command}");
                _send?.Invoke(command);
            }
            return true;
        }

        /// <summary>The host's answer to the last command (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            ModLog.Info($"[Trade] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the exchange: " + result.Error));
        }

        private static ItemTransfer ToWire(TransferCommand c) => new ItemTransfer
        {
            Amount = c.Amount,
            FromSide = (sbyte)c.FromSide,
            ToSide = (sbyte)c.ToSide,
            ItemId = c.ElementToTransfer.EquipmentElement.Item?.StringId ?? "",
            ModifierId = c.ElementToTransfer.EquipmentElement.ItemModifier?.StringId ?? "",
            IsQuestItem = c.ElementToTransfer.EquipmentElement.IsQuestItem,
            ElementAmount = Math.Max(c.ElementToTransfer.Amount, 0),
            FromEquipmentIndex = (sbyte)c.FromEquipmentIndex,
            ToEquipmentIndex = (sbyte)c.ToEquipmentIndex,
            CharacterId = c.Character?.StringId ?? "",
        };
    }
}

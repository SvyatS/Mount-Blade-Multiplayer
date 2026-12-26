using HarmonyLib;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Diagnostics;
using System;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.ViewModelCollection.ArmyManagement;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Armies
{
    /// <summary>
    /// Client side of armies (M2.1b).
    ///   - The army management screen works as in single player; its Done (ArmyManagementVM.ExecuteDone)
    ///     would create the army, call parties and spend influence locally. On a client it sends what
    ///     the player confirmed to the host instead (HostArmy); the army arrives through replication.
    ///   - Dismissing a party from the army in a settlement's overlay becomes the same command.
    ///   - The map screen learns about the player's army from the game's own calls when the army is
    ///     created or left; here the replicated army appearing or vanishing makes those calls.
    /// </summary>
    [UsesGameApi]
    internal static class ClientArmy
    {
        private static Action<IMessage> _send;
        private static uint _sequence;

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            _seenArmy = null;
            _seenMembers = -1;
            _seenAttached = -1;
        }

        /// <summary>The host's answer to the last command (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        public static uint LastSequence => _sequence;

        private static readonly System.Reflection.FieldInfo PartiesToRemove = GameApi.Field(typeof(ArmyManagementVM), "_partiesToRemove");
        private static readonly System.Reflection.FieldInfo BoostedCohesion = GameApi.Field(typeof(ArmyManagementVM), "_boostedCohesion");
        private static readonly System.Reflection.FieldInfo OnClose = GameApi.Field(typeof(ArmyManagementVM), "_onClose");

        /// <summary>Replaces ArmyManagementVM.ExecuteDone on a client; same early exits as the original.</summary>
        public static void Done(ArmyManagementVM screen)
        {
            if (!screen.CanAffordInfluenceCost) return;
            MBBindingList<ArmyManagementItemVM> cart = screen.PartiesInCart;
            if (cart.Count == 1 && cart[0].IsMainHero)
            {
                screen.ExecuteDisbandArmy(); // asks, then comes back here with the player's party taken out
                return;
            }
            MBBindingList<ArmyManagementItemVM> removed = (MBBindingList<ArmyManagementItemVM>)PartiesToRemove.GetValue(screen);
            int boosted = (int)BoostedCohesion.GetValue(screen);
            MobileParty main = MobileParty.MainParty;
            var command = new ArmyCommand
            {
                Sequence = ++_sequence,
                ShownCost = screen.TotalCost,
                CohesionBoosts = (byte)Math.Min(byte.MaxValue, boosted / 10),
                Disband = removed.Any(i => i.Party == main),
            };
            if (!command.Disband)
            {
                if (cart.Count > 1) command.CallPartyIds = cart.Where(i => i.Party != main).Select(i => i.Party.StringId).ToList();
                command.ReleasePartyIds = removed.Where(i => i.Party != main).Select(i => i.Party.StringId).ToList();
            }
            removed.Clear();
            ((Action)OnClose.GetValue(screen))?.Invoke();
            if (!command.Disband && command.CohesionBoosts == 0 && command.ReleasePartyIds.Count == 0 &&
                command.CallPartyIds.All(id => main.Army != null && main.Army.Parties.Any(p => p.StringId == id)))
            {
                return; // confirmed without changes
            }
            Send(command);
        }

        /// <summary>The settlement overlay's "dismiss from army" for a party of the player's own army.</summary>
        public static void Dismiss(MobileParty party)
        {
            if (party?.Army == null || party.Army.LeaderParty != MobileParty.MainParty || party == MobileParty.MainParty) return;
            Send(new ArmyCommand { Sequence = ++_sequence, ReleasePartyIds = { party.StringId } });
        }

        private static void Send(ArmyCommand command)
        {
            ModLog.Info($"[Army] -> host: {command}");
            _send?.Invoke(command);
        }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            ModLog.Info($"[Army] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the army orders: " + result.Error));
        }

        private static Army _seenArmy;
        private static int _seenMembers = -1, _seenAttached = -1;

        /// <summary>Every frame in the game: tells the map screen when the player's army changed.</summary>
        public static void Tick()
        {
            MobileParty main = MobileParty.MainParty;
            if (main == null) return;
            Army army = main.Army;
            int members = army?.Parties.Count ?? -1;
            int attached = army?.LeaderParty?.AttachedParties.Count ?? -1;
            if (army != _seenArmy)
            {
                Army old = _seenArmy;
                _seenArmy = army;
                ModLog.Info($"[Army] Own army: {old?.Name?.ToString() ?? "-"} -> {army?.Name?.ToString() ?? "-"}" +
                            (army != null ? $", leader {army.LeaderParty?.StringId}, {members} parties" : ""));
                if (army == null && old != null) InformationManager.DisplayMessage(new InformationMessage(old.LeaderParty == main ? "Your army has been disbanded." : "You have left the army."));
                // MapState.OnArmyCreated / OnLeaveArmy: the map screen adds or removes its army overlay.
                MapState map = Game.Current?.GameStateManager?.GameStates.OfType<MapState>().FirstOrDefault();
                if (army != null) map?.OnArmyCreated(main);
                else map?.OnLeaveArmy();
            }
            if (members != _seenMembers || attached != _seenAttached)
            {
                _seenMembers = members;
                _seenAttached = attached;
                if (army != null) CampaignEventDispatcher.Instance.OnArmyOverlaySetDirty();
            }
        }
    }
}

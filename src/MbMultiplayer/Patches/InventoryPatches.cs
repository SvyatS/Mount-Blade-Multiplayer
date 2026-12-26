using HarmonyLib;
using Helpers;
using MbMultiplayer.Session;
using MbMultiplayer.Trade;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Inventory;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Inventory screens in co-op (M2.5b).
    /// Client: the screen's moves are recorded and sent to the host on Done instead of being kept
    /// (ClientInventory). Slaughtering and donating commit at once in the game, so they are off for now.
    /// Host: while a remote player's moves are replayed (HostInventory), the logic's view of "the
    /// player's encounter" and the Trade skill's bookkeeping belong to that player.
    /// </summary>
    [HarmonyPatch(typeof(InventoryLogic))]
    internal static class InventoryPatches
    {
        private static bool IsClient => CoopSession.Role == CoopRole.Client;

        [HarmonyPatch]
        private static class Initialize
        {
            private static MethodBase TargetMethod() =>
                AccessTools.GetDeclaredMethods(typeof(InventoryLogic))
                    .FirstOrDefault(m => m.Name == nameof(InventoryLogic.Initialize) && m.GetParameters()[1].ParameterType == typeof(ItemRoster));

            private static void Postfix(InventoryLogic __instance, ItemRoster leftItemRoster, ItemRoster rightItemRoster, bool isTrading,
                                        InventoryScreenHelper.InventoryMode inventoryMode)
            {
                if (!IsClient) return;
                try
                {
                    ClientInventory.OnInitialize(__instance, leftItemRoster, rightItemRoster, isTrading, inventoryMode);
                }
                catch (System.Exception ex)
                {
                    ModLog.Error("[Trade] Could not record the state before an inventory screen", ex);
                }
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch("ProcessTransferCommand")]
        private static void Transfer(InventoryLogic __instance, TransferCommand command)
        {
            if (IsClient) ClientInventory.OnTransfer(__instance, command);
        }

        [HarmonyPostfix]
        [HarmonyPatch("ResetLogic")]
        private static void Reset(InventoryLogic __instance)
        {
            if (IsClient) ClientInventory.OnReset(__instance);
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(InventoryLogic.DoneLogic))]
        private static bool Done(InventoryLogic __instance, ref bool __result)
        {
            if (!IsClient) return true;
            __result = ClientInventory.Done(__instance);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(InventoryLogic.CanSlaughterItem))]
        private static bool CanSlaughter(ref bool __result) => NotOnClient(ref __result);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(InventoryLogic.CanDonateItem))]
        private static bool CanDonate(ref bool __result) => NotOnClient(ref __result);

        private static bool NotOnClient(ref bool result)
        {
            if (!IsClient) return true;
            result = false;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(InventoryLogic.CurrentSettlementComponent), MethodType.Getter)]
        private static bool ReplaySettlement(ref SettlementComponent __result)
        {
            HostInventory.Replay replay = HostInventory.Current;
            if (replay == null) return true;
            __result = replay.Settlement;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(InventoryLogic.CurrentMobileParty), MethodType.Getter)]
        private static bool ReplayParty(ref MobileParty __result)
        {
            HostInventory.Replay replay = HostInventory.Current;
            if (replay == null) return true;
            __result = replay.Party;
            return false;
        }
    }

    /// <summary>
    /// Host: a remote player's exchange goes to the Trade skill only, with that player's purchase
    /// history. The event's other listeners are quests, which so far belong to the host alone.
    /// </summary>
    [HarmonyPatch(typeof(CampaignEventDispatcher), nameof(CampaignEventDispatcher.OnPlayerInventoryExchange))]
    internal static class RemoteExchangePatch
    {
        private static bool Prefix(List<(ItemRosterElement, int)> purchasedItems, List<(ItemRosterElement, int)> soldItems, bool isTrading)
        {
            HostInventory.Replay replay = HostInventory.Current;
            if (replay == null) return true;
            PlayerTradeHistory.Record(replay.Player, purchasedItems, soldItems, isTrading);
            return false;
        }
    }
}

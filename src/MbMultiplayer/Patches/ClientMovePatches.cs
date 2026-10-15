using HarmonyLib;
using MbMultiplayer.Commands;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Session;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// On a client, the map UI orders the main party with MobileParty.SetMove* (MapState.ProcessTravel,
    /// keyboard movement, clicks on parties and settlements). Each such order becomes a command to
    /// the host and does not change the local world: the party's state comes only from the host.
    /// Orders the client cannot give yet (raid, siege, patrol...) are dropped.
    /// </summary>
    [HarmonyPatch(typeof(MobileParty))]
    internal static class ClientMovePatches
    {
        /// <summary>True: let the original run. On a client, the main party's orders never run locally.</summary>
        private static bool Intercept(MobileParty party, MoveParty command)
        {
            if (CoopSession.Role != CoopRole.Client || party != MobileParty.MainParty) return true;
            if (command == null)
            {
                ModLog.Info("[Commands] Order not supported in co-op yet; dropped");
                return false;
            }
            command.NoPath = party.ForceAiNoPathMode;
            ClientCommands.Move(command);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveModeHold))]
        private static bool Hold(MobileParty __instance) =>
            CoopSession.Role != CoopRole.Client || Intercept(__instance, new MoveParty { Kind = MoveKind.Hold });

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveGoToPoint))]
        private static bool GoToPoint(MobileParty __instance, CampaignVec2 point, MobileParty.NavigationType navigationType) =>
            CoopSession.Role != CoopRole.Client || Intercept(__instance, new MoveParty
            {
                Kind = MoveKind.GoToPoint,
                X = point.X,
                Y = point.Y,
                OnLand = point.IsOnLand,
                Navigation = (byte)navigationType,
            });

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveGoToSettlement))]
        private static bool GoToSettlement(MobileParty __instance, Settlement settlement, MobileParty.NavigationType navigationType, bool isTargetingThePort) =>
            CoopSession.Role != CoopRole.Client || Intercept(__instance, settlement == null ? null : new MoveParty
            {
                Kind = MoveKind.GoToSettlement,
                TargetId = settlement.StringId,
                Navigation = (byte)navigationType,
                TargetPort = isTargetingThePort,
            });

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveEngageParty))]
        private static bool Engage(MobileParty __instance, MobileParty party, MobileParty.NavigationType navigationType) =>
            CoopSession.Role != CoopRole.Client || Intercept(__instance, PartyOrder(MoveKind.EngageParty, party, navigationType, false));

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveEscortParty))]
        private static bool Escort(MobileParty __instance, MobileParty mobileParty, MobileParty.NavigationType navigationType, bool isTargetingPort) =>
            CoopSession.Role != CoopRole.Client || Intercept(__instance, PartyOrder(MoveKind.EscortParty, mobileParty, navigationType, isTargetingPort));

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveGoAroundParty))]
        private static bool GoAround(MobileParty __instance, MobileParty party, MobileParty.NavigationType navigationType) =>
            CoopSession.Role != CoopRole.Client || Intercept(__instance, PartyOrder(MoveKind.GoAroundParty, party, navigationType, false));

        private static MoveParty PartyOrder(MoveKind kind, MobileParty target, MobileParty.NavigationType navigation, bool port) =>
            target == null ? null : new MoveParty { Kind = kind, TargetId = target.StringId, Navigation = (byte)navigation, TargetPort = port };

        // Orders without a co-op command yet: never applied locally on a client.
        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveGoToInteractablePoint))]
        private static bool InteractablePoint(MobileParty __instance) => Unsupported(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMovePatrolAroundPoint))]
        private static bool PatrolPoint(MobileParty __instance) => Unsupported(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMovePatrolAroundSettlement))]
        private static bool PatrolSettlement(MobileParty __instance) => Unsupported(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveRaidSettlement))]
        private static bool Raid(MobileParty __instance) => Unsupported(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveBesiegeSettlement))]
        private static bool Besiege(MobileParty __instance) => Unsupported(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveDefendSettlement))]
        private static bool Defend(MobileParty __instance) => Unsupported(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MobileParty.SetMoveToNearestLand))]
        private static bool NearestLand(MobileParty __instance) => Unsupported(__instance);

        private static bool Unsupported(MobileParty party) => CoopSession.Role != CoopRole.Client || Intercept(party, null);
    }
}

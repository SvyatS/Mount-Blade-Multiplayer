using HarmonyLib;
using Helpers;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Screens;
using MbMultiplayer.Session;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.ViewModelCollection.CharacterDeveloper;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// The party screen in co-op (M2.6b). Client: it works on copies and its moves go to the host
    /// (ClientPartyScreen). Host: while a remote player's moves are replayed, the logic does not see the
    /// party screen the host may have open itself.
    /// </summary>
    [HarmonyPatch(typeof(PartyScreenLogic))]
    internal static class PartyScreenPatches
    {
        private static bool IsClient => CoopSession.Role == CoopRole.Client;

        [HarmonyPrefix]
        [HarmonyPatch(nameof(PartyScreenLogic.Initialize))]
        private static void BeforeInitialize(PartyScreenLogic __instance, ref PartyScreenLogicInitializationData initializationData)
        {
            if (IsClient) ClientPartyScreen.OnInitialize(__instance, ref initializationData);
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(PartyScreenLogic.Initialize))]
        private static void AfterInitialize(PartyScreenLogic __instance)
        {
            if (IsClient) ClientPartyScreen.AfterInitialize(__instance);
        }

        /// <summary>The methods that carry out one move ("transfer all" makes single transfers).</summary>
        [HarmonyPatch]
        private static class Moves
        {
            private static readonly string[] Names = { "TransferTroop", "UpgradeTroop", "RecruitPrisoner", "ShiftTroop", "SortTroops" };

            private static IEnumerable<MethodBase> TargetMethods() =>
                Names.Select(name => GameApi.Method(typeof(PartyScreenLogic), name)).Where(m => m != null);

            private static void Prefix(PartyScreenLogic __instance, out long __state) =>
                __state = IsClient ? PartyMoves.Fingerprint(__instance) : 0;

            private static void Postfix(PartyScreenLogic __instance, PartyScreenLogic.PartyCommand command, long __state)
            {
                if (IsClient && PartyMoves.Fingerprint(__instance) != __state) ClientPartyScreen.OnMove(__instance, command);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(PartyScreenLogic.Reset))]
        private static void Reset(PartyScreenLogic __instance)
        {
            if (IsClient) ClientPartyScreen.OnReset(__instance);
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(PartyScreenLogic.SavePartyScreenData))]
        private static void Saved(PartyScreenLogic __instance)
        {
            if (IsClient) ClientPartyScreen.OnSaved(__instance);
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(PartyScreenLogic.ResetToLastSavedPartyScreenData))]
        private static void BackToSaved(PartyScreenLogic __instance)
        {
            if (IsClient) ClientPartyScreen.OnBackToSaved(__instance);
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(PartyScreenLogic.DoneLogic))]
        private static bool Done(PartyScreenLogic __instance, ref bool __result)
        {
            if (!IsClient) return true;
            __result = ClientPartyScreen.Done(__instance);
            return false;
        }

        /// <summary>What the screen's opener does with the result would change the client's world.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(PartyScreenLogic.OnPartyScreenClosed))]
        private static bool Closed(PartyScreenLogic __instance)
        {
            if (!IsClient) return true;
            ClientPartyScreen.OnClosed(__instance);
            return false;
        }

        /// <summary>Executing a prisoner happens at once in the game, not on Done; not in co-op yet.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(PartyScreenLogic.IsExecutable))]
        private static bool Executable(ref bool __result)
        {
            if (!IsClient) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(PartyScreenHelper), nameof(PartyScreenHelper.GetActivePartyState))]
        private static class HostScreen
        {
            private static bool Prefix(ref PartyState __result)
            {
                if (!HostPartyScreen.IsReplaying) return true;
                __result = null;
                return false;
            }
        }
    }

    /// <summary>Client: the character screen's choices go to the host (ClientDevelopment, M2.6c).</summary>
    [HarmonyPatch(typeof(CharacterDeveloperVM), nameof(CharacterDeveloperVM.ApplyAllChanges))]
    internal static class DevelopmentPatches
    {
        private static bool Prefix(CharacterDeveloperVM __instance)
        {
            if (CoopSession.Role != CoopRole.Client) return true;
            ClientDevelopment.Apply(__instance);
            return false;
        }
    }
}

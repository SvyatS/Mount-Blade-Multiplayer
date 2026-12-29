using HarmonyLib;
using MbMultiplayer.Armies;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Session;
using System.Collections.Generic;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameComponents;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.ViewModelCollection.ArmyManagement;
using TaleWorlds.CampaignSystem.ViewModelCollection.GameMenu.Overlay;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Client side of armies (M2.1b): the army management screen and the settlement overlay order the
    /// host (ClientArmy); nothing else on a client may create an army or change who is in one — the
    /// army fields of parties and armies change only through replication.
    /// </summary>
    [UsesGameApi]
    [HarmonyPatch]
    internal static class ArmyPatches
    {
        private static bool IsClient => CoopSession.Role == CoopRole.Client;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ArmyManagementVM), nameof(ArmyManagementVM.ExecuteDone))]
        private static bool Done(ArmyManagementVM __instance)
        {
            if (!IsClient) return true;
            ClientArmy.Done(__instance);
            return false;
        }

        private static readonly TextObject OtherPlayer =
            new TextObject("{=mbmp_army_player}Another player's party: they decide for themselves (not in co-op yet).");

        /// <summary>Another player's party cannot be called into an army: that player would have to agree.</summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(DefaultArmyManagementCalculationModel), nameof(DefaultArmyManagementCalculationModel.CheckPartyEligibility))]
        private static void Eligibility(MobileParty party, ref bool __result, ref TextObject explanation)
        {
            if (!__result || !IsClient || CoopPlayersBehavior.Current?.IsPlayerHero(party?.LeaderHero) != true) return;
            __result = false;
            explanation = OtherPlayer;
        }

        private static readonly FieldInfo ContextMenuItem = GameApi.Field(typeof(GameMenuOverlay), "_contextMenuItem");

        /// <summary>
        /// Settlement overlay. Talking always takes the game's quick way, a conversation over the map: the other
        /// one walks into the settlement (a mission). "Dismiss" a party of the player's army goes to the host; joining a lord's
        /// army and fetching a clan member are not in co-op yet.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(GameMenuOverlay), "ExecuteTroopAction")]
        private static bool OverlayAction(GameMenuOverlay __instance, ref object o)
        {
            if (!IsClient) return true;
            switch (o?.ToString())
            {
                case "ArmyDismiss":
                    PartyBase party = (ContextMenuItem.GetValue(__instance) as GameMenuPartyItemVM)?.Party;
                    ClientArmy.Dismiss(party?.MobileParty);
                    return false;
                case "Conversation":
                    o = System.Enum.Parse(o.GetType(), "QuickConversation");
                    return true;
                case "ConverseWithLeader":
                    SettlementTalks.Open((ContextMenuItem.GetValue(__instance) as GameMenuPartyItemVM)?.Party?.LeaderHero);
                    return false;
                case "TakeToParty":
                    InformationManager.DisplayMessage(new InformationMessage("This is not available in co-op yet."));
                    return false;
                case "JoinArmy":
                    InformationManager.DisplayMessage(new InformationMessage("Joining a lord's army is not available in co-op yet."));
                    return false;
                default:
                    return true;
            }
        }

        // The client's world changes only through replication.

        private static readonly Dictionary<string, int> Blocked = new Dictionary<string, int>();

        private static bool Block(MethodBase __originalMethod)
        {
            if (!IsClient) return true;
            string name = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
            Blocked.TryGetValue(name, out int n);
            Blocked[name] = n + 1;
            if (n < 3) ModLog.Info($"[Army] Blocked {name} on the client (the host owns the world)");
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MobileParty), nameof(MobileParty.Army), MethodType.Setter)]
        private static bool SetArmy(MethodBase __originalMethod) => Block(__originalMethod);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MobileParty), nameof(MobileParty.AttachedTo), MethodType.Setter)]
        private static bool SetAttachedTo(MethodBase __originalMethod) => Block(__originalMethod);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Kingdom), nameof(Kingdom.CreateArmy))]
        private static bool CreateArmy(MethodBase __originalMethod) => Block(__originalMethod);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Army), nameof(Army.BoostCohesionWithInfluence))]
        private static bool Boost(MethodBase __originalMethod) => Block(__originalMethod);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Army), nameof(Army.AddPartyToMergedParties))]
        private static bool Merge(MethodBase __originalMethod) => Block(__originalMethod);
    }
}

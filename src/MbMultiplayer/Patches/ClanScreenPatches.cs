using HarmonyLib;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Screens;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement.Categories;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement.ClanPartyItem;
using TaleWorlds.Library;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Client: what the clan screen does becomes an order to the host (ClientClan). The game's actions it
    /// calls are no-ops on a client (ClientWorldPatches); those that only this screen calls there are
    /// caught before that (Priority.First).
    /// </summary>
    [HarmonyPatch]
    internal static class ClanScreenPatches
    {
        private static bool IsClient => CoopSession.Role == CoopRole.Client;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ClanManagementVM), nameof(ClanManagementVM.RefreshValues))]
        private static void Opened(ClanManagementVM __instance)
        {
            if (IsClient) ClientClan.OnScreen(__instance);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanPartiesVM), "AssignHeroToRole")]
        private static bool Role(ClanPartiesVM __instance, Hero hero, PartyRole role)
        {
            if (!IsClient) return true;
            ClientClan.Send(ClanOrder.AssignRole, hero, __instance.CurrentSelectedParty?.Party?.MobileParty?.StringId, (int)role);
            return false;
        }

        /// <summary>For a hero of the player's own party the game opens a party screen to choose the soldiers (ClientPartyScreen).</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanPartiesVM), "CreateNewClanParty")]
        private static bool Create(Hero newLeader)
        {
            if (!IsClient || newLeader.PartyBelongedTo == MobileParty.MainParty) return true;
            ClientClan.Send(ClanOrder.CreateParty, newLeader);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanPartiesVM), "OnPartyLeaderChanged")]
        private static bool Leader(ClanPartiesVM __instance, Hero newLeader)
        {
            if (!IsClient) return true;
            if (newLeader == null) return false; // disbanding follows
            if (__instance.CurrentSelectedParty is ClanPartyItemWithHeroVM) NotYet();
            else ClientClan.Send(ClanOrder.ChangeLeader, newLeader, __instance.CurrentSelectedParty?.Party?.MobileParty?.StringId);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanPartiesVM), "OnDisbandCurrentParty")]
        private static bool Disband(ClanPartiesVM __instance)
        {
            if (!IsClient) return true;
            if (__instance.CurrentSelectedParty is ClanPartyItemWithHeroVM) NotYet();
            else ClientClan.Send(ClanOrder.DisbandParty, null, __instance.CurrentSelectedParty?.Party?.MobileParty?.StringId);
            return false;
        }

        /// <summary>Host: clan members waiting in a town win over its people for every player's clan, not only the host's.</summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(EmissarySystemCampaignBehavior), "DailyTick")]
        private static void Emissaries(EmissarySystemCampaignBehavior __instance, MethodBase __originalMethod)
        {
            if (CoopSession.Role != CoopRole.Host || PlayerContext.IsSwitched || CoopPlayersBehavior.Current == null) return;
            foreach (Hero player in CoopPlayersBehavior.Current.RemotePlayerHeroes().ToList())
            {
                PlayerContext.Scope scope = PlayerContext.Enter(player);
                if (scope == null) continue;
                try
                {
                    __originalMethod.Invoke(__instance, null);
                }
                finally
                {
                    PlayerContext.Exit(scope);
                }
            }
        }

        private static void NotYet() => InformationManager.DisplayMessage(new InformationMessage("This is not available in co-op yet."));

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MobileParty), nameof(MobileParty.SetWagePaymentLimit))]
        private static bool WageLimit(MobileParty __instance, int newLimit)
        {
            if (!IsClient) return true;
            ClientClan.SetWageLimit(__instance, newLimit);
            return false;
        }

        [HarmonyPatch(typeof(ClanFinanceExpenseItemVM), MethodType.Constructor, typeof(MobileParty))]
        private static class BuildingExpenses
        {
            private static void Prefix() => ClientClan.BuildingScreen = true;

            private static void Finalizer() => ClientClan.BuildingScreen = false;
        }

        /// <summary>What a party may do on its own; the screen's switches write it to the leader. In the order of ClanCommand.PartyOptions.</summary>
        [HarmonyPatch]
        private static class PartyOptions
        {
            private static readonly string[] Names =
            {
                nameof(Hero.CanJoinArmy), nameof(Hero.CanRaid), nameof(Hero.CanDonateTroopsToGarrison), nameof(Hero.CanHaveFleet),
            };

            private static IEnumerable<MethodBase> TargetMethods() =>
                Names.Select(name => (MethodBase)GameApi.Setter(typeof(Hero), name)).Where(m => m != null);

            private static bool Prefix(Hero __instance, bool value, MethodBase __originalMethod)
            {
                if (!IsClient) return true;
                int option = Array.IndexOf(Names, __originalMethod.Name.Substring("set_".Length));
                bool now = option == 0 ? __instance.CanJoinArmy : option == 1 ? __instance.CanRaid : option == 2 ? __instance.CanDonateTroopsToGarrison : __instance.CanHaveFleet;
                if (now != value) ClientClan.Send(ClanOrder.PartyOption, __instance, value: ClanCommand.PartyOption(option, value));
                return false;
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(ChangeGovernorAction), nameof(ChangeGovernorAction.Apply))]
        private static bool Governor(Town fortification, Hero governor)
        {
            if (!IsClient) return true;
            ClientClan.Send(ClanOrder.AssignGovernor, governor, fortification.Settlement.StringId);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ChangeGovernorAction), nameof(ChangeGovernorAction.RemoveGovernorOfIfExists))]
        private static bool NoGovernor(Town town)
        {
            if (!IsClient) return true;
            if (town.Governor != null) ClientClan.Send(ClanOrder.AssignGovernor, null, town.Settlement.StringId);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(TeleportHeroAction), nameof(TeleportHeroAction.ApplyDelayedTeleportToSettlement))]
        private static bool SendMember(Hero heroToBeMoved, Settlement targetSettlement)
        {
            if (!IsClient) return true;
            ClientClan.Send(ClanOrder.SendToSettlement, heroToBeMoved, targetSettlement.StringId);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(TeleportHeroAction), nameof(TeleportHeroAction.ApplyDelayedTeleportToParty))]
        private static bool Recall(Hero heroToBeMoved, MobileParty party)
        {
            if (!IsClient) return true;
            if (party == MobileParty.MainParty) ClientClan.Send(ClanOrder.Recall, heroToBeMoved);
            return false;
        }

        /// <summary>The editor paints the clan's own banner at once.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanManagementVM), nameof(ClanManagementVM.ExecuteOpenBannerEditor))]
        private static bool Banner()
        {
            if (!IsClient) return true;
            NotYet();
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanManagementVM), "OnChangeClanNameDone")]
        private static bool RenameClan(string newClanName)
        {
            if (!IsClient) return true;
            ClientClan.Send(ClanOrder.RenameClan, text: newClanName);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ClanLordItemVM), "OnNamingHeroOver")]
        private static bool RenameHero(ClanLordItemVM __instance, string suggestedName)
        {
            if (!IsClient) return true;
            ClientClan.Send(ClanOrder.RenameHero, __instance.GetHero(), text: suggestedName);
            return false;
        }
    }
}

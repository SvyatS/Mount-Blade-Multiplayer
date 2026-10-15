using HarmonyLib;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Localization;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Client side: the client's world is a copy of the host's and changes only through replication.
    /// Game code the client runs (menus, screens, load-time behaviors) must not change it:
    ///   - every campaign action (TaleWorlds.CampaignSystem.Actions, Apply*) is a no-op on a client;
    ///     those a player may take become orders to the host instead (leaving a settlement);
    ///   - menu options without a co-op implementation yet are shown disabled.
    /// </summary>
    internal static class ClientWorldPatches
    {
        /// <summary>
        /// Menu options a client can use so far: leaving a town, castle or village; its market and
        /// volunteers; waiting there; leaving the gate of a town or castle it may not enter.
        /// </summary>
        private static readonly HashSet<string> AllowedOptions = new HashSet<string>
        {
            "town_leave", "leave", "trade", "recruit_volunteers",
            "town_wait", "village_wait", "wait_leave",
            "town_outside_leave",
        };

        private static readonly TextObject NotYet = new TextObject("{=mbmp_not_yet}Not available in co-op yet");
        private static readonly Action<GameMenuOption, TextObject> SetTooltip =
            AccessTools.MethodDelegate<Action<GameMenuOption, TextObject>>(AccessTools.PropertySetter(typeof(GameMenuOption), nameof(GameMenuOption.Tooltip)));

        private static readonly Dictionary<string, int> Blocked = new Dictionary<string, int>();

        public static void Apply(Harmony harmony)
        {
            MethodInfo leave = AccessTools.Method(typeof(LeaveSettlementAction), nameof(LeaveSettlementAction.ApplyForParty));
            harmony.Patch(leave, prefix: new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), nameof(Leave))));

            var block = new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), nameof(Block)));
            int patched = 0;
            IEnumerable<MethodInfo> actions = typeof(LeaveSettlementAction).Assembly.GetTypes()
                .Where(t => t.Namespace == "TaleWorlds.CampaignSystem.Actions")
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("Apply") && !m.IsGenericMethodDefinition && m != leave);
            foreach (MethodInfo method in actions)
            {
                try
                {
                    harmony.Patch(method, prefix: block);
                    patched++;
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Client] Could not guard {method.DeclaringType?.Name}.{method.Name}", ex);
                }
            }
            // Waiting in a village: the game walks the party out of the village while it waits; a
            // client's party stays in (leaving would be an order to the host and close the menu).
            harmony.Patch(AccessTools.Method(AccessTools.TypeByName("TaleWorlds.CampaignSystem.CampaignBehaviors.PlayerTownVisitCampaignBehavior"),
                                             "game_menu_wait_village_on_consequence"),
                          prefix: new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), nameof(WaitInVillage))));
            // At a gate the host decided the party stays outside; the gate menu must not switch to the
            // inside menu because the client's own access check disagrees (e.g. a besieged ally).
            harmony.Patch(AccessTools.Method(typeof(GameMenu), nameof(GameMenu.SwitchToMenu), new[] { typeof(string) }),
                          prefix: new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), nameof(StayAtGate))));
            // Battles start on the host (M4); a client's encounter never starts one itself.
            harmony.Patch(AccessTools.Method(typeof(PlayerEncounter), nameof(PlayerEncounter.StartBattle)), prefix: block);
            harmony.Patch(AccessTools.Method(typeof(GameMenuOption), nameof(GameMenuOption.GetConditionsHold)),
                          postfix: new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), nameof(OptionCondition))));
            harmony.Patch(AccessTools.Method(typeof(ConversationSentence), "RunClickableCondition"),
                          postfix: new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), nameof(LineCondition))));
            ModLog.Info($"[Client] {patched} campaign actions are no-ops on a client");
        }

        /// <summary>
        /// Player lines a client can choose so far: trading with a caravan, asking for news, leaving
        /// in peace (M2.5b2). Others (robbing, quests...) are shown disabled.
        /// </summary>
        private static readonly HashSet<string> AllowedLines = new HashSet<string>
        {
            "caravan_buy_products", "caravan_trade_rumors", "caravan_trade_rumors_player_answer", "caravan_talk_leave",
            "player_decided_to_not_fight_1", "player_decided_to_not_fight_2",
            "player_caravan_trade_rumors", "player_caravan_talk_not_leave", "player_caravan_talk_leave", "player_caravan_nevermind",
        };

        private static void LineCondition(ConversationSentence __instance, ref bool __result)
        {
            if (!__result || CoopSession.Role != CoopRole.Client || !__instance.IsPlayer || AllowedLines.Contains(__instance.Id)) return;
            __result = false;
            __instance.HintText = NotYet;
        }

        private static bool Block(MethodBase __originalMethod)
        {
            if (CoopSession.Role != CoopRole.Client) return true;
            string name = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
            Blocked.TryGetValue(name, out int n);
            Blocked[name] = n + 1;
            if (n < 3) ModLog.Info($"[Client] Blocked {name} (the host owns the world)");
            return false;
        }

        private static readonly HashSet<string> InsideMenus = new HashSet<string> { "town", "castle", "town_inside_criminal" };

        private static bool StayAtGate(string menuId)
        {
            if (CoopSession.Role != CoopRole.Client || ClientEncounters.Gate == null || !InsideMenus.Contains(menuId)) return true;
            ModLog.Info($"[Client] Gate of {ClientEncounters.Gate.StringId}: not switching to '{menuId}' (the host keeps the party outside)");
            return false;
        }

        private static bool WaitInVillage()
        {
            if (CoopSession.Role != CoopRole.Client) return true;
            GameMenu.SwitchToMenu("village_wait_menus");
            return false;
        }

        private static bool Leave(MobileParty mobileParty)
        {
            if (CoopSession.Role != CoopRole.Client) return true;
            if (mobileParty == MobileParty.MainParty) ClientEncounters.RequestLeave(mobileParty.CurrentSettlement);
            return false;
        }

        private static void OptionCondition(GameMenuOption __instance, ref bool __result)
        {
            if (!__result || CoopSession.Role != CoopRole.Client || AllowedOptions.Contains(__instance.IdString)) return;
            __instance.SetEnable(false);
            SetTooltip(__instance, NotYet);
        }
    }
}

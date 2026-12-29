using HarmonyLib;
using MbMultiplayer.Diagnostics;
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
    [UsesGameApi]
    internal static class ClientWorldPatches
    {
        /// <summary>
        /// Menu options a client can use so far: leaving a town, castle or village; its market and
        /// volunteers; waiting there; leaving the gate of a town or castle it may not enter; a town's
        /// tavern district and keep, for the people there (SettlementTalks); garrison, dungeon and ransom.
        /// </summary>
        private static readonly HashSet<string> AllowedOptions = new HashSet<string>
        {
            "town_leave", "leave", "trade", "recruit_volunteers",
            "town_wait", "village_wait", "wait_leave",
            "town_outside_leave",
            "town_backstreet", "town_backstreet_back", "town_keep", "town_castle_back", "town_keep_bribe_back", "settlement_go_back_to_center",
            // Garrison, dungeon and ransom: party screens (ClientPartyScreen).
            "manage_garrison", "leave_troops_to_garrison", "town_lords_hall_go_to_dungeon", "castle_prison", "town_keep_dungeon_back",
            "town_prison_leave_prisoners", "town_prison_manage_prisoners", "sell_all_prisoners", "sell_some_prisoners",
            ClientBattles.SendTroopsOption, ClientBattles.RetreatOption, ClientBattles.SurrenderOption,
        };

        private static readonly TextObject NotYet = new TextObject("{=mbmp_not_yet}Not available in co-op yet");
        private static readonly Action<GameMenuOption, TextObject> SetTooltip =
            GameApi.Delegate<Action<GameMenuOption, TextObject>>(GameApi.Setter(typeof(GameMenuOption), nameof(GameMenuOption.Tooltip)));

        private static readonly Dictionary<string, int> Blocked = new Dictionary<string, int>();

        private static readonly List<(MethodInfo Target, string Prefix, string Postfix)> Targets = new List<(MethodInfo, string, string)>();
        private static readonly List<MethodInfo> Actions = new List<MethodInfo>();

        private static void Add(MethodInfo target, string prefix = null, string postfix = null)
        {
            if (target != null) Targets.Add((target, prefix, postfix));
        }

        /// <summary>Finds the methods to patch, without patching them.</summary>
        public static void Register()
        {
            if (Actions.Count > 0) return;
            MethodInfo leave = GameApi.Method(typeof(LeaveSettlementAction), nameof(LeaveSettlementAction.ApplyForParty));
            Add(leave, prefix: nameof(Leave));
            Actions.AddRange(typeof(LeaveSettlementAction).Assembly.GetTypes()
                .Where(t => t.Namespace == "TaleWorlds.CampaignSystem.Actions")
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("Apply") && !m.IsGenericMethodDefinition && m != leave));
            // About 170 of them; far fewer means they moved elsewhere and the client's world is open.
            GameApi.Record("actions", "TaleWorlds.CampaignSystem.Actions.*.Apply*", Actions.Count >= 150);

            // Waiting in a village: the game walks the party out of the village while it waits; a
            // client's party stays in (leaving would be an order to the host and close the menu).
            Add(GameApi.Method(GameApi.Type("TaleWorlds.CampaignSystem.CampaignBehaviors.PlayerTownVisitCampaignBehavior"),
                               "game_menu_wait_village_on_consequence"), prefix: nameof(WaitInVillage));
            // At a gate the host decided the party stays outside; the gate menu must not switch to the
            // inside menu because the client's own access check disagrees (e.g. a besieged ally).
            Add(GameApi.Method(typeof(GameMenu), nameof(GameMenu.SwitchToMenu), typeof(string)), prefix: nameof(StayAtGate));
            // Battles start on the host (M4); a client's encounter never starts one itself.
            Add(GameApi.Method(typeof(PlayerEncounter), nameof(PlayerEncounter.StartBattle)), prefix: nameof(Block));
            Add(GameApi.Method(typeof(GameMenuOption), nameof(GameMenuOption.GetConditionsHold)), postfix: nameof(OptionCondition));
            Add(GameApi.Method(typeof(ConversationSentence), "RunClickableCondition"), postfix: nameof(LineCondition));
            Add(GameApi.Method(typeof(ConversationSentence), "RunConsequence"), prefix: nameof(LineConsequence));
        }

        public static void Apply(Harmony harmony)
        {
            Register();
            foreach ((MethodInfo target, string prefix, string postfix) in Targets) Patch(harmony, target, prefix, postfix);
            int patched = Actions.Count(action => Patch(harmony, action, nameof(Block), null));
            ModLog.Info($"[Client] {patched} campaign actions are no-ops on a client");
        }

        private static bool Patch(Harmony harmony, MethodInfo target, string prefix, string postfix)
        {
            HarmonyMethod Own(string name) => name == null ? null : new HarmonyMethod(AccessTools.Method(typeof(ClientWorldPatches), name));
            try
            {
                harmony.Patch(target, prefix: Own(prefix), postfix: Own(postfix));
                return true;
            }
            catch (Exception ex)
            {
                GameApi.Record("client patch", $"{target.DeclaringType?.Name}.{target.Name}", false);
                ModLog.Error($"[Client] Could not patch {target.DeclaringType?.Name}.{target.Name}", ex);
                return false;
            }
        }

        /// <summary>
        /// Player lines a client can choose so far: trading with a caravan, asking for news, leaving
        /// in peace (M2.5b2); introducing oneself to a lord, small talk, leaving; hiring a wanderer; a
        /// notable's support (M2.6a). Others (robbing, quests...) are shown disabled.
        /// </summary>
        private static readonly HashSet<string> AllowedLines = new HashSet<string>
        {
            "caravan_buy_products", "caravan_trade_rumors", "caravan_trade_rumors_player_answer", "caravan_talk_leave",
            "player_decided_to_not_fight_1", "player_decided_to_not_fight_2",
            "player_caravan_trade_rumors", "player_caravan_talk_not_leave", "player_caravan_talk_leave", "player_caravan_nevermind",
            "lord_meet_player_as_liege_response", "lord_meet_player_response1", "lord_meet_player_response2", "lord_meet_player_response3",
            "main_option_discussions_3", "lord_ask_ruling_philosophy", "hero_special_request",
            "main_option_questions_1", "lord_talk_ask_something_2_4", "player_is_leaving_neutral_or_friendly",
            // Mercenary service: the two lines that sign and end the contract are the host's (Conversations).
            "player_want_to_join_faction_as_mercenary_or_vassal", "player_is_offering_mercenary", "player_is_offering_join_cancel",
            "mercenary_player_accepts", "mercenary_player_rejects", "player_joined_2", "player_joined_3",
            "player_want_to_end_mercenary_service", "lord_ask_exit_service_confirm", "lord_ask_exit_service_confirm_no",
            // Wanderers: their story, hiring them (the paying line is the host's).
            "wanderer_meet_player_response1", "wanderer_meet_player_response2", "wanderer_meet_player_response1_2", "wanderer_meet_player_response2_2",
            "lord_talk_ask_something_2_3", "main_option_faction_hire", "companion_hire_capacity_full",
            "player_companion_hire_response_1", "player_companion_hire_response_2", "lord_in_main_party_meet_player_response",
            // Notables lending their support (the agreeing lines are the host's).
            "notable_support_request", "notable_support_player_decision_accept", "notable_support_player_decision_reject",
            "notable_support_end", "notable_support_end_agreement", "notable_support_end_rejection",
        };

        private static void LineCondition(ConversationSentence __instance, ref bool __result)
        {
            if (!__result || CoopSession.Role != CoopRole.Client || !__instance.IsPlayer || AllowedLines.Contains(__instance.Id)) return;
            __result = false;
            __instance.HintText = NotYet;
        }

        /// <summary>A line that changes the world is an order to the host.</summary>
        private static bool LineConsequence(ConversationSentence __instance) =>
            CoopSession.Role != CoopRole.Client || !Conversations.SendToHost(__instance);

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

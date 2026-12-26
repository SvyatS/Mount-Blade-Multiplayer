using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using System;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Client side of a hostile encounter (D30): the menu with the player's choices, the wait while the
    /// host simulates the battle, and the report. The game's own encounter menu is not used: it works
    /// on a battle of the local main party that it starts and runs itself.
    /// </summary>
    internal static class ClientBattles
    {
        public const string ChoiceMenu = "mbmp_hostile_encounter", BattleMenu = "mbmp_battle";
        public const string SendTroopsOption = "mbmp_send_troops", RetreatOption = "mbmp_retreat", SurrenderOption = "mbmp_surrender";

        private static Action<IMessage> _send;
        private static EncounterOffer _offer;
        private static bool _answered;
        private static bool? _busy;

        /// <summary>The encounter waiting for the player's choice, or null.</summary>
        public static EncounterOffer Offer => _answered ? null : _offer;

        public static EncounterResult LastResult { get; private set; }

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            _offer = null;
            _answered = false;
            _busy = null;
            LastResult = null;
        }

        /// <summary>In every co-op campaign, when its menus are built.</summary>
        public static void AddMenus(CampaignGameStarter starter)
        {
            starter.AddGameMenu(ChoiceMenu, "{=!}{MBMP_ENCOUNTER_TEXT}", args =>
            {
                MobileParty enemy = Enemy;
                TextObject text = _offer != null && _offer.PlayerAttacks
                    ? new TextObject("{=mbmp_caught}You have caught up with {ENEMY} ({NUMBER}). Your party counts {OWN}.")
                    : new TextObject("{=mbmp_caught_by}{ENEMY} ({NUMBER}) has caught up with you. Your party counts {OWN}.");
                text.SetTextVariable("ENEMY", enemy?.Name ?? TextObject.GetEmpty());
                text.SetTextVariable("NUMBER", CountMen(enemy));
                text.SetTextVariable("OWN", CountMen(MobileParty.MainParty));
                MBTextManager.SetTextVariable("MBMP_ENCOUNTER_TEXT", text);
                args.MenuContext.SetBackgroundMeshName(enemy?.MapFaction?.Culture?.EncounterBackgroundMesh ?? "wait_fallback");
            });
            starter.AddGameMenuOption(ChoiceMenu, SendTroopsOption, "{=QfMeoKOm}Send troops.", args =>
            {
                args.optionLeaveType = GameMenuOption.LeaveType.OrderTroopsToAttack;
                if (_offer?.CanFight == false) Disable(args, "{=mbmp_nobody_fights}Nobody in your party is able to fight.");
                return true;
            }, args => Choose(EncounterAction.SendTroops));
            starter.AddGameMenuOption(ChoiceMenu, RetreatOption, "{=!}{MBMP_RETREAT_TEXT}", args =>
            {
                bool attacks = _offer?.PlayerAttacks == true;
                args.optionLeaveType = attacks ? GameMenuOption.LeaveType.Leave : GameMenuOption.LeaveType.LeaveTroopsAndFlee;
                MBTextManager.SetTextVariable("MBMP_RETREAT_TEXT", attacks ? new TextObject("{=2YYRyrOO}Leave...") : new TextObject("{=qNgGoqmI}Try to get away."));
                if (attacks) return true;
                if (_offer == null || _offer.RetreatCost < 0) Disable(args, "{=MTbOGRCF}You don't have enough men!");
                else
                {
                    args.Tooltip = new TextObject("{=mbmp_retreat_cost}{NUMBER} soldiers and a part of your baggage will be lost.");
                    args.Tooltip.SetTextVariable("NUMBER", _offer.RetreatCost);
                }
                return true;
            }, args => Choose(EncounterAction.Retreat));
            starter.AddGameMenuOption(ChoiceMenu, SurrenderOption, "{=3nT5wWzb}Surrender.", args =>
            {
                args.optionLeaveType = GameMenuOption.LeaveType.Surrender;
                return _offer?.PlayerAttacks != true;
            }, args => Choose(EncounterAction.Surrender));

            starter.AddGameMenu(BattleMenu, "{=mbmp_battle}Your troops are fighting. You wait for the outcome...",
                args => args.MenuContext.SetBackgroundMeshName(Enemy?.MapFaction?.Culture?.EncounterBackgroundMesh ?? "wait_fallback"));
        }

        private static MobileParty Enemy =>
            _offer == null ? null : Campaign.Current?.CampaignObjectManager.Find<MobileParty>(_offer.EnemyId);

        private static int CountMen(MobileParty party)
        {
            int men = party?.MemberRoster.TotalManCount ?? 0;
            if (party != null)
            {
                foreach (MobileParty attached in party.AttachedParties) men += attached.MemberRoster.TotalManCount;
            }
            return men;
        }

        private static void Disable(MenuCallbackArgs args, string why)
        {
            args.IsEnabled = false;
            args.Tooltip = new TextObject(why);
        }

        /// <summary>The player's choice in the menu.</summary>
        private static void Choose(EncounterAction action)
        {
            if (_offer == null || _answered) return;
            _answered = true;
            ModLog.Info($"[Battles] -> host: {action} {_offer.EnemyId}");
            _send?.Invoke(new EncounterChoice { Action = action, EnemyId = _offer.EnemyId });
            GameMenu.SwitchToMenu(BattleMenu);
        }

        public static void OnOffer(EncounterOffer offer)
        {
            ModLog.Info($"[Battles] <- host: {offer}");
            _offer = offer;
            _answered = false;
            LastResult = null;
        }

        public static void OnResult(EncounterResult result)
        {
            ModLog.Info($"[Battles] <- host: {result}");
            LastResult = result;
            _offer = null;
            _answered = false;
            if (result.Outcome == EncounterOutcome.NoBattle)
            {
                if (result.Died > 0) ModLog.Show($"You got away from {result.EnemyName}. Soldiers lost: {result.Died}");
                return;
            }
            string outcome = result.Outcome == EncounterOutcome.Won ? "Victory" : result.Outcome == EncounterOutcome.Lost ? "Defeat" : "The battle ended without a winner";
            string text = $"{outcome}: {result.EnemyName}.\nDied: {result.Died}, wounded: {result.Wounded}.";
            if (result.Outcome == EncounterOutcome.Won) text += $"\nPrisoners: {result.Prisoners}, items: {result.Items}, gold: {result.Gold}, renown: {result.Renown:F1}.";
            ModLog.Info("[Battles] " + text.Replace('\n', ' '));
            InformationManager.ShowInquiry(new InquiryData(outcome, text, true, false, new TextObject("{=oHaWR73d}Ok").ToString(), "", null, null));
        }

        /// <summary>Every frame on the map. True while an encounter or a battle owns the screen.</summary>
        public static bool Tick()
        {
            string open = Campaign.Current.CurrentMenuContext?.GameMenu?.StringId;
            // Kept until the battle is gone from the replicated world, so the map is not free for a moment in between.
            bool fighting = MobileParty.MainParty?.MapEvent != null || (_offer != null && _answered);
            string wanted = fighting ? BattleMenu : _offer != null ? ChoiceMenu : null;
            if (wanted == null)
            {
                if (open == ChoiceMenu || open == BattleMenu) GameMenu.ExitToLast();
                return false;
            }
            if (open == wanted) return true;
            if (Campaign.Current.ConversationManager.IsConversationInProgress) return true;
            if (PlayerEncounter.Current != null) PlayerEncounter.Finish();
            else if (open == null) GameMenu.ActivateGameMenu(wanted);
            else GameMenu.SwitchToMenu(wanted);
            return true;
        }

        /// <summary>Tells the host when the player is occupied with something that would stop the world in single player.</summary>
        public static void ReportBusy()
        {
            if (_send == null) return;
            bool busy = !(GameStateManager.Current?.ActiveState is MapState) || Campaign.Current.CurrentMenuContext != null
                        || Campaign.Current.ConversationManager.IsConversationInProgress || InformationManager.IsAnyInquiryActive();
            if (busy == _busy) return;
            _busy = busy;
            _send(new PlayerBusy { Busy = busy });
        }
    }
}

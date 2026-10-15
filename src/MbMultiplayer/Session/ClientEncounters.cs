using HarmonyLib;
using MbMultiplayer.Core.Commands;
using System;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Client side of encounters (M2.5): the host moves the player's party into a settlement
    /// (RemoteEncounters); the client sees that through replication (MainParty.CurrentSettlement) and
    /// shows the settlement's menu the way the game does after entering — a local encounter and the
    /// town, castle or village menu — without changing the world itself. Leaving is an order to the
    /// host (LeaveSettlement on the client becomes a SettlementCommand).
    /// </summary>
    internal static class ClientEncounters
    {
        private static readonly MethodInfo CreateLocationEncounter = AccessTools.Method(typeof(PlayerEncounter), "CreateLocationEncounter");

        private static Action<SettlementCommand> _send;
        private static Settlement _shown;

        /// <summary>Left by the player's order; not shown again until the host has moved the party out.</summary>
        private static Settlement _leaving;

        public static void Attach(Action<SettlementCommand> send)
        {
            _send = send;
            _shown = null;
            _leaving = null;
        }

        /// <summary>Every frame while in the game.</summary>
        public static void Tick()
        {
            if (_send == null || !(GameStateManager.Current?.ActiveState is MapState)) return;
            Settlement current = MobileParty.MainParty?.CurrentSettlement;

            if (current == null)
            {
                _leaving = null;
                if (_shown != null) Close("the party is no longer in " + _shown.StringId);
                return;
            }
            if (current == _leaving || _shown == current) return;
            if (PlayerEncounter.Current != null || Campaign.Current.CurrentMenuContext != null) return;
            Open(current);
        }

        private static void Open(Settlement settlement)
        {
            string menu = settlement.IsTown ? "town" : settlement.IsCastle ? "castle" : settlement.IsVillage ? "village" : null;
            if (menu == null) return;
            try
            {
                PlayerEncounter.Start();
                PlayerEncounter.Current.SetupFields(MobileParty.MainParty.Party, settlement.Party);
                CreateLocationEncounter.Invoke(null, new object[] { settlement });
                GameMenu.ActivateGameMenu(menu);
                _shown = settlement;
                ModLog.Info($"[Encounters] In {settlement.StringId} ({settlement.Name}): menu {menu}");
            }
            catch (Exception ex)
            {
                _shown = settlement; // do not retry every frame
                ModLog.Error($"[Encounters] Could not open the menu of {settlement.StringId}", ex);
            }
        }

        private static void Close(string reason)
        {
            ModLog.Info($"[Encounters] Menu closed: {reason}");
            _shown = null;
            if (PlayerEncounter.Current != null) PlayerEncounter.Finish();
        }

        /// <summary>The menu's Leave on the client (LeaveSettlementAction for the main party).</summary>
        public static void RequestLeave(Settlement settlement)
        {
            // PlayerEncounter.Finish after the menu's Leave asks to leave once more.
            if (_send == null || settlement == null || settlement == _leaving) return;
            _leaving = settlement;
            _shown = null;
            ModLog.Info($"[Encounters] -> host: leave {settlement.StringId}");
            _send(new SettlementCommand { Kind = SettlementCommandKind.Leave, SettlementId = settlement.StringId });
        }
    }
}

using MbMultiplayer.Diagnostics;
using HarmonyLib;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using System;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Client side of encounters. The host changes the world; the client shows the encounter the way
    /// the game does, as a local encounter over its copy of the world.
    ///   - Settlements (M2.5a): the host moves the player's party in (RemoteEncounters); the client sees
    ///     that through replication (MainParty.CurrentSettlement) and opens the town, castle or
    ///     village menu. Leaving is an order to the host (LeaveSettlement becomes a SettlementCommand).
    ///   - Meetings (M2.5b2): the host tells the client it has met a party (RemoteMeetings holds both);
    ///     the client talks to its leader on the map, as PlayerEncounter.DoMeeting does, and tells the
    ///     host when the conversation is over. Unlike the game, no encounter menu is involved: after a
    ///     meeting its menu would start a battle.
    ///   - Gates (M2.5d): a town or castle the player may not fully enter shows its gate menu.
    /// </summary>
    [UsesGameApi]
    internal static class ClientEncounters
    {
        private static readonly MethodInfo CreateLocationEncounter = GameApi.Method(typeof(PlayerEncounter), "CreateLocationEncounter");

        private static Action<IMessage> _send;
        private static Settlement _shown;

        /// <summary>Left by the player's order; not shown again until the host has moved the party out.</summary>
        private static Settlement _leaving;

        /// <summary>A meeting the host started, to open as soon as the map is free; the meeting in progress.</summary>
        private static MobileParty _pendingMeeting, _meeting;
        private static bool _meetingOver;

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            _shown = null;
            _leaving = null;
            _pendingMeeting = null;
            _meeting = null;
            _meetingOver = false;
            _pendingGate = null;
            _gate = null;
        }

        /// <summary>Every frame while in the game.</summary>
        public static void Tick()
        {
            if (_send == null || !(GameStateManager.Current?.ActiveState is MapState)) return;
            if (ClientCaptivity.Tick() || ClientBattles.Tick())
            {
                // Whatever was open is over; the host has ended its side already.
                _shown = null;
                _pendingMeeting = _meeting = null;
                _pendingGate = _gate = null;
                return;
            }
            if (TickMeeting()) return;
            Settlement current = MobileParty.MainParty?.CurrentSettlement;
            if (current != null && Campaign.Current.ConversationManager.IsConversationInProgress)
            {
                EndIfNothingToSay();
                return;
            }

            if (current == null)
            {
                _leaving = null;
                if (_shown != null) Close("the party is no longer in " + _shown.StringId);
                return;
            }
            if (_shown == current) SettlementTalks.Tick(current);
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
                SettlementTalks.Refresh(settlement); // before the menu: its overlay lists the people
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

        // ------------------------------------------------------------ meetings

        /// <summary>The party being talked to, or null.</summary>
        public static MobileParty Meeting => _meeting;

        public static void OnMeeting(PartyMeeting message)
        {
            ModLog.Info($"[Encounters] <- host: meeting {message}");
            if (message.Kind == MeetingKind.Gate)
            {
                _pendingGate = Settlement.Find(message.TargetId);
                return;
            }
            MobileParty party = Campaign.Current?.CampaignObjectManager.Find<MobileParty>(message.TargetId);
            if (message.Kind == MeetingKind.Begin)
            {
                if (party == null) SendMeetingEnd(message.TargetId);
                else _pendingMeeting = party;
            }
            else if (party != null && party == _pendingMeeting)
            {
                _pendingMeeting = null;
            }
            else if (party != null && party == _meeting)
            {
                // Ended by the host (a battle, a timeout): leave the conversation.
                if (Campaign.Current.ConversationManager.IsConversationInProgress) Campaign.Current.ConversationManager.EndConversation();
                _meetingOver = true;
            }
        }

        /// <summary>True while a meeting owns the map (nothing else to do this frame).</summary>
        private static bool TickMeeting()
        {
            if (TickGate()) return true;
            if (_meeting != null)
            {
                EndIfNothingToSay();
                if (_meetingOver && !Campaign.Current.ConversationManager.IsConversationInProgress) FinishMeeting();
                return true;
            }
            if (_pendingMeeting == null || PlayerEncounter.Current != null || Campaign.Current.CurrentMenuContext != null) return false;

            MobileParty target = _pendingMeeting;
            _pendingMeeting = null;
            try
            {
                PlayerEncounter.Start();
                PlayerEncounter.Current.SetupFields(MobileParty.MainParty.Party, target.Party);
                _meeting = target;
                _meetingOver = false;
                Campaign.Current.ConversationManager.ConversationEndOneShot += OnConversationEnd;
                PlayerEncounter.DoMeeting();
                ModLog.Info($"[Encounters] Talking to {target.StringId} ({target.Name})");
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Encounters] Could not start the meeting with {target.StringId}", ex);
                _meetingOver = true;
            }
            return true;
        }

        /// <summary>
        /// Lines that are not in co-op yet are disabled (ClientWorldPatches). Where that leaves no answer at
        /// all, the player could neither go on nor leave: end the conversation for them.
        /// </summary>
        private static void EndIfNothingToSay()
        {
            ConversationManager conversation = Campaign.Current.ConversationManager;
            if (_meetingOver || !conversation.IsConversationInProgress || conversation.CurOptions == null) return;
            if (conversation.CurOptions.Count == 0 || conversation.CurOptions.Exists(o => o.IsClickable)) return;
            ModLog.Info($"[Encounters] No line available in co-op ({string.Join(", ", conversation.CurOptions.ConvertAll(o => o.Id))}); leaving the conversation");
            TaleWorlds.Library.InformationManager.DisplayMessage(new TaleWorlds.Library.InformationMessage("This conversation is not available in co-op yet."));
            conversation.EndConversation();
        }

        private static void OnConversationEnd() => _meetingOver = true;

        // ------------------------------------------------------------ at the gate (M2.5d)

        /// <summary>A town or castle the host keeps the party out of; the one whose gate menu is shown.</summary>
        private static Settlement _pendingGate, _gate;

        /// <summary>The settlement whose gate menu is open, or null.</summary>
        public static Settlement Gate => _gate;

        /// <summary>
        /// The host stopped the party at a gate: show the gate menu, as the game does for a party it
        /// keeps outside (an encounter with the settlement without entering it). Its Leave finishes
        /// the encounter; the party already stands still on the host.
        /// </summary>
        private static bool TickGate()
        {
            if (_gate != null)
            {
                if (PlayerEncounter.Current != null && MobileParty.MainParty.CurrentSettlement == null) return true;
                ModLog.Info($"[Encounters] Gate menu of {_gate.StringId} closed");
                _gate = null;
            }
            if (_pendingGate == null || PlayerEncounter.Current != null || Campaign.Current.CurrentMenuContext != null) return false;

            Settlement settlement = _pendingGate;
            _pendingGate = null;
            if (MobileParty.MainParty.CurrentSettlement != null) return false;
            try
            {
                PlayerEncounter.Start();
                PlayerEncounter.Current.SetupFields(MobileParty.MainParty.Party, settlement.Party);
                _gate = settlement;
                GameMenu.ActivateGameMenu(settlement.IsTown ? "town_outside" : "castle_outside");
                ModLog.Info($"[Encounters] At the gate of {settlement.StringId} ({settlement.Name})");
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Encounters] Could not open the gate menu of {settlement.StringId}", ex);
                _gate = null;
                if (PlayerEncounter.Current != null) PlayerEncounter.Finish();
            }
            return true;
        }

        private static void FinishMeeting()
        {
            MobileParty target = _meeting;
            _meeting = null;
            _meetingOver = false;
            if (PlayerEncounter.Current != null) PlayerEncounter.Finish();
            ModLog.Info($"[Encounters] Meeting with {target.StringId} over");
            SendMeetingEnd(target.StringId);
        }

        private static void SendMeetingEnd(string partyId) =>
            _send?.Invoke(new PartyMeeting { Kind = MeetingKind.End, TargetId = partyId });
    }
}

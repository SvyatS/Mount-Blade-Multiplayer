using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Trade;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Client side of the party screen (M2.6b): upgrading, ordering and dismissing troops, recruiting
    /// and releasing prisoners. The screen works on copies of the party's rosters, so the client's world
    /// stays as it is; the moves are recorded and go to the host on Done (HostPartyScreen). Only the
    /// inventory is the real one (upgrades take horses from it): it is put back when the screen closes,
    /// and replicated state waits until then (CoopSession), as with the inventory screen.
    /// </summary>
    internal static class ClientPartyScreen
    {
        private sealed class Session
        {
            /// <summary>The player's own party screen; other kinds (garrison, donation, loot) come later.</summary>
            public bool Supported;
            public readonly List<PartyMove> Moves = new List<PartyMove>();
            public int SavedMoves;
            public ItemRosterState Items;
            public long Start;
        }

        private static readonly ConditionalWeakTable<PartyScreenLogic, Session> Sessions = new ConditionalWeakTable<PartyScreenLogic, Session>();
        private static readonly TextObject NoTalk = new TextObject("{=mbmp_not_yet}Not available in co-op yet");
        private static Action<IMessage> _send;
        private static uint _sequence;

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            LastResult = null;
        }

        /// <summary>The host's answer to the last command (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        /// <summary>True while a party screen of the local player is open: hold back replicated state.</summary>
        public static bool IsEditing =>
            _send != null && GameStateManager.Current?.ActiveState is PartyState state && state.PartyScreenLogic != null &&
            Sessions.TryGetValue(state.PartyScreenLogic, out _);

        /// <summary>Before PartyScreenLogic.Initialize: the screen gets copies of the rosters.</summary>
        public static void OnInitialize(PartyScreenLogic logic, ref PartyScreenLogicInitializationData data)
        {
            if (_send == null) return;
            PartyBase main = PartyBase.MainParty;
            var session = new Session
            {
                Supported = data.IsDismissMode && data.LeftOwnerParty == null && data.LeftPartyName == null && data.RightOwnerParty == main
                            && data.RightMemberRoster == main.MemberRoster && data.RightPrisonerRoster == main.PrisonRoster
                            && data.LeftMemberRoster.Count == 0 && data.LeftPrisonerRoster.Count == 0,
                Items = new ItemRosterState(main.ItemRoster),
            };
            data.RightMemberRoster = PartyMoves.Detached(data.RightMemberRoster);
            data.RightPrisonerRoster = PartyMoves.Detached(data.RightPrisonerRoster);
            data.LeftMemberRoster = PartyMoves.Detached(data.LeftMemberRoster);
            data.LeftPrisonerRoster = PartyMoves.Detached(data.LeftPrisonerRoster);
            data.CanTalkToTroopDelegate = CannotTalk;
            Sessions.Remove(logic);
            Sessions.Add(logic, session);
            ModLog.Info($"[Party] Screen opened{(session.Supported ? "" : " (this kind is not supported)")}");
        }

        public static void AfterInitialize(PartyScreenLogic logic)
        {
            if (Sessions.TryGetValue(logic, out Session session)) session.Start = PartyMoves.Fingerprint(logic);
        }

        private static bool CannotTalk(Hero hero, PartyScreenLogic.TroopType type, PartyScreenLogic.PartyRosterSide side, PartyBase leftParty, out TextObject reason)
        {
            reason = NoTalk;
            return false;
        }

        /// <summary>A move the screen has made (one that changed nothing is not reported).</summary>
        public static void OnMove(PartyScreenLogic logic, PartyScreenLogic.PartyCommand command)
        {
            if (!Sessions.TryGetValue(logic, out Session session)) return;
            PartyMove move = PartyMoves.ToWire(command);
            if (move != null) session.Moves.Add(move);
        }

        public static void OnReset(PartyScreenLogic logic)
        {
            if (Sessions.TryGetValue(logic, out Session session)) session.Moves.Clear();
        }

        /// <summary>The upgrade and recruit pop-ups can be cancelled on their own: the logic saves its state before them.</summary>
        public static void OnSaved(PartyScreenLogic logic)
        {
            if (Sessions.TryGetValue(logic, out Session session)) session.SavedMoves = session.Moves.Count;
        }

        public static void OnBackToSaved(PartyScreenLogic logic)
        {
            if (Sessions.TryGetValue(logic, out Session session) && session.Moves.Count > session.SavedMoves)
            {
                session.Moves.RemoveRange(session.SavedMoves, session.Moves.Count - session.SavedMoves);
            }
        }

        /// <summary>Replaces PartyScreenLogic.DoneLogic on a client; false keeps the screen open.</summary>
        public static bool Done(PartyScreenLogic logic)
        {
            if (!Sessions.TryGetValue(logic, out Session session)) return true;
            if (logic.CurrentData.PartyGoldChangeAmount < 0 && Hero.MainHero.Gold < -logic.CurrentData.PartyGoldChangeAmount)
            {
                MBInformationManager.AddQuickInformation(GameTexts.FindText("str_inventory_popup_player_not_enough_gold"));
                return false;
            }
            bool changed = session.Moves.Count > 0 && PartyMoves.Fingerprint(logic) != session.Start;
            Finish(logic, session);
            if (!changed)
            {
                ModLog.Info("[Party] Screen closed without changes");
            }
            else if (!session.Supported || session.Moves.Count > PartyScreenCommand.MaxMoves)
            {
                InformationManager.DisplayMessage(new InformationMessage(
                    session.Supported ? "Too many changes at once; nothing was changed." : "This party screen is not available in co-op yet; nothing was changed."));
            }
            else
            {
                var command = new PartyScreenCommand { Sequence = ++_sequence, Moves = session.Moves };
                ModLog.Info($"[Party] -> host: {command}: {string.Join(", ", command.Moves)}");
                _send?.Invoke(command);
            }
            return true;
        }

        /// <summary>The screen is closed, by Done or by Cancel.</summary>
        public static void OnClosed(PartyScreenLogic logic)
        {
            if (Sessions.TryGetValue(logic, out Session session)) Finish(logic, session);
        }

        private static void Finish(PartyScreenLogic logic, Session session)
        {
            session.Items.Restore();
            Sessions.Remove(logic);
        }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            ModLog.Info($"[Party] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the party changes: " + result.Error));
        }
    }
}

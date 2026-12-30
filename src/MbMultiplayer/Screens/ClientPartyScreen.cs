using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Trade;
using Helpers;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Client side of the party screen (M2.6b): upgrading, ordering and dismissing troops, recruiting
    /// and releasing prisoners; moving troops and prisoners to a garrison, a dungeon, an ally or another
    /// party of the clan; ransom. The screen works on copies of the party's rosters, so the client's world
    /// stays as it is; the moves are recorded and go to the host on Done (HostPartyScreen). Only the
    /// inventory is the real one (upgrades take horses from it): it is put back when the screen closes,
    /// and replicated state waits until then (CoopSession), as with the inventory screen.
    /// </summary>
    internal static class ClientPartyScreen
    {
        private sealed class Session
        {
            /// <summary>Loot, quests and the like come later.</summary>
            public bool Supported;
            public PartyScreenKind Kind;
            public string TargetId = "";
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

        private static PartyScreenKind _opening;
        private static string _openingTarget;

        /// <summary>The game is opening the screen of this kind: the next logic initialized is its.</summary>
        public static void BeginOpening(PartyScreenKind kind, string targetId)
        {
            _opening = kind;
            _openingTarget = targetId;
        }

        public static void EndOpening()
        {
            _opening = PartyScreenKind.Own;
            _openingTarget = null;
        }

        /// <summary>
        /// The garrison screen of a settlement that has no garrison party. The game creates one first; on a
        /// client that is the host's to do, once the player leaves somebody there.
        /// </summary>
        public static void OpenEmptyGarrison(Settlement settlement, bool donating)
        {
            PartyScreenHelper.OpenScreenWithCondition(
                donating ? PartyScreenHelper.TroopTransferableDelegate : (IsTroopTransferableDelegate)PartyScreenHelper.ClanManageTroopTransferableDelegate,
                null, (a, b, c, d, e, f, g, h, i) => true, null,
                PartyScreenLogic.TransferState.Transferable, PartyScreenLogic.TransferState.NotTransferable, settlement.Name,
                (int)Campaign.Current.Models.PartySizeLimitModel.CalculateGarrisonPartySizeLimit(settlement).ResultNumber,
                showProgressBar: false, isDonating: donating, PartyScreenHelper.PartyScreenMode.TroopsManage);
        }

        /// <summary>The menu's "ransom your prisoners": all but the locked ones, as moves of the ransom screen.</summary>
        public static void RansomAll()
        {
            var command = new PartyScreenCommand { Kind = PartyScreenKind.Ransom, TargetId = MobileParty.MainParty.CurrentSettlement?.StringId ?? "" };
            foreach (TroopRosterElement e in MobilePartyHelper.GetPlayerPrisonersPlayerCanSell().GetTroopRoster())
            {
                command.Moves.Add(new PartyMove { Kind = PartyMoveKind.Transfer, Prisoners = true, TroopId = e.Character.StringId, Count = e.Number, Wounded = e.WoundedNumber });
            }
            if (command.Moves.Count > 0) Send(command);
        }

        private static void Send(PartyScreenCommand command)
        {
            command.Sequence = ++_sequence;
            ModLog.Info($"[Party] -> host: {command}: {string.Join(", ", command.Moves)}");
            _send?.Invoke(command);
        }

        /// <summary>Before PartyScreenLogic.Initialize: the screen gets copies of the rosters.</summary>
        public static void OnInitialize(PartyScreenLogic logic, ref PartyScreenLogicInitializationData data)
        {
            if (_send == null) return;
            PartyBase main = PartyBase.MainParty;
            var session = new Session
            {
                Kind = _opening,
                TargetId = _openingTarget ?? "",
                Supported = _opening != PartyScreenKind.Own || data.IsDismissMode && data.LeftOwnerParty == null && data.LeftPartyName == null && data.RightOwnerParty == main
                            && data.RightMemberRoster == main.MemberRoster && data.RightPrisonerRoster == main.PrisonRoster
                            && data.LeftMemberRoster.Count == 0 && data.LeftPrisonerRoster.Count == 0,
                Items = new ItemRosterState(main.ItemRoster),
            };
            if (session.Kind == PartyScreenKind.ManageGarrison) data.IsTroopUpgradesDisabled = true; // also without a garrison party yet
            data.RightMemberRoster = PartyMoves.Detached(data.RightMemberRoster);
            data.RightPrisonerRoster = PartyMoves.Detached(data.RightPrisonerRoster);
            data.LeftMemberRoster = PartyMoves.Detached(data.LeftMemberRoster);
            data.LeftPrisonerRoster = PartyMoves.Detached(data.LeftPrisonerRoster);
            data.CanTalkToTroopDelegate = CannotTalk;
            Sessions.Remove(logic);
            Sessions.Add(logic, session);
            ModLog.Info($"[Party] Screen opened: {session.Kind} {session.TargetId}{(session.Supported ? "" : " (this kind is not supported)")}");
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
            bool changed = session.Kind == PartyScreenKind.CreateParty || session.Moves.Count > 0 && PartyMoves.Fingerprint(logic) != session.Start;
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
                Send(new PartyScreenCommand { Kind = session.Kind, TargetId = session.TargetId, Moves = session.Moves });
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
            MbMultiplayer.Session.SettlementTalks.MenuChanged();
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the party changes: " + result.Error));
        }
    }
}

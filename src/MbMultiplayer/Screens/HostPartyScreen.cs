using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Session;
using MbMultiplayer.Trade;
using Helpers;
using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Host side of the party screen (M2.6b): replays a remote player's moves through the game's own
    /// PartyScreenLogic, run as that player (PlayerContext), so costs, experience and the effects of
    /// Done are the game's.
    ///
    /// The moves are first tried on copies of the rosters. The logic's own Reset is no way back from a
    /// refused move: it empties the real roster and fills it again, which takes the player's hero out of
    /// their party for a moment.
    /// </summary>
    [UsesGameApi]
    internal static class HostPartyScreen
    {
        /// <summary>The effects of Done in the player's own party screen: dismissed troops leave, prisoners go free.</summary>
        private static readonly PartyPresentationDoneButtonDelegate DismissDone =
            GameApi.Delegate<PartyPresentationDoneButtonDelegate>(GameApi.Method(typeof(PartyScreenHelper), "DismissDoneHandler"));

        /// <summary>True while a remote player's moves run: the logic must not look at the host's own screen.</summary>
        public static bool IsReplaying { get; private set; }

        public static CommandResult Apply(RemotePlayer player, PartyScreenCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.PartyScreenCommand, Sequence = command.Sequence };
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            string error = party == null || party.LeaderHero != hero ? "the player leads no party"
                : party.MapEvent != null ? "the party is in a battle"
                : RemoteBattles.IsChoosing(party) ? "the party has met an enemy"
                : command.Moves.Count == 0 ? "nothing to do"
                : null;
            if (error == null)
            {
                var released = new List<Hero>();
                foreach (TroopRosterElement e in party.PrisonRoster.GetTroopRoster())
                {
                    if (e.Character.IsHero) released.Add(e.Character.HeroObject);
                }
                PlayerContext.Scope scope = PlayerContext.Enter(hero);
                IsReplaying = true;
                try
                {
                    error = Try(hero, party, command.Moves, out List<PartyMove> moves);
                    if (error == null) Run(party, moves, result);
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Party] Replaying {command} for {hero.StringId} failed", ex);
                    error = "error: " + ex.Message;
                }
                finally
                {
                    IsReplaying = false;
                    PlayerContext.Exit(scope);
                }
                // Also after an error: part of the moves may have been made.
                Collect(hero, party, touched);
                touched.AddRange(released);
            }
            result.Applied = error == null;
            if (error != null) result.Error = error;
            return result;
        }

        /// <summary>
        /// Tries the moves on copies. A refused move refuses the command, except one that only orders the
        /// list: the party may have changed since the player opened the screen, and the order is not worth it.
        /// </summary>
        private static string Try(Hero hero, MobileParty party, List<PartyMove> wire, out List<PartyMove> moves)
        {
            moves = new List<PartyMove>(wire.Count);
            var items = new ItemRosterState(party.ItemRoster);
            try
            {
                PartyScreenLogic logic = Create(party, PartyMoves.Detached(party.MemberRoster), PartyMoves.Detached(party.PrisonRoster));
                foreach (PartyMove move in wire)
                {
                    string error = Make(logic, move);
                    if (error == null) moves.Add(move);
                    else if (!move.OnlyOrder) return $"{move}: {error}";
                }
                int cost = -logic.CurrentData.PartyGoldChangeAmount;
                return cost > 0 && hero.Gold < cost ? $"not enough gold ({hero.Gold}, needs {cost})" : null;
            }
            finally
            {
                items.Restore();
            }
        }

        private static void Run(MobileParty party, List<PartyMove> moves, CommandResult result)
        {
            PartyScreenLogic logic = Create(party, party.MemberRoster, party.PrisonRoster);
            foreach (PartyMove move in moves)
            {
                string error = Make(logic, move);
                if (error == null) result.Count++;
                else if (!move.OnlyOrder)
                {
                    // It worked on the copies a moment ago. What was done so far is paid for below.
                    ModLog.Error($"[Party] {move} worked in the trial but not on the party: {error}");
                    result.Error = $"{move}: {error}";
                    break;
                }
            }
            result.Total = -logic.CurrentData.PartyGoldChangeAmount;
            logic.RemoveZeroCounts();
            if (!logic.DoneLogic(isForced: true)) throw new InvalidOperationException("the game refused the changes");
            party.MemberRoster.UpdateVersion(); // changing the order does not
            party.PrisonRoster.UpdateVersion();
        }

        private static string Make(PartyScreenLogic logic, PartyMove move)
        {
            PartyScreenLogic.PartyCommand command = PartyMoves.ToGame(move, logic, out string error);
            if (command == null) return error;
            if (!logic.ValidateCommand(command)) return "the game does not allow it";
            logic.AddCommand(command);
            return null;
        }

        /// <summary>The logic of the player's own party screen, without the screen (PartyScreenHelper.OpenPartyScreen).</summary>
        private static PartyScreenLogic Create(MobileParty party, TroopRoster members, TroopRoster prisoners)
        {
            var logic = new PartyScreenLogic();
            logic.Initialize(new PartyScreenLogicInitializationData
            {
                RightOwnerParty = party.Party,
                RightLeaderHero = party.LeaderHero,
                RightPartyName = party.Name,
                RightMemberRoster = members,
                RightPrisonerRoster = prisoners,
                RightPartyMembersSizeLimit = party.Party.PartySizeLimit,
                RightPartyPrisonersSizeLimit = party.Party.PrisonerSizeLimit,
                LeftMemberRoster = TroopRoster.CreateDummyTroopRoster(),
                LeftPrisonerRoster = TroopRoster.CreateDummyTroopRoster(),
                TroopTransferableDelegate = PartyScreenHelper.TroopTransferableDelegate,
                PartyPresentationDoneButtonDelegate = DismissDone,
                MemberTransferState = PartyScreenLogic.TransferState.Transferable,
                PrisonerTransferState = PartyScreenLogic.TransferState.Transferable,
                AccompanyingTransferState = PartyScreenLogic.TransferState.NotTransferable,
                IsDismissMode = true,
            });
            return logic;
        }

        private static void Collect(Hero hero, MobileParty party, List<object> touched)
        {
            touched.Add(hero);
            touched.Add(hero.HeroDeveloper);
            touched.Add(party);
            touched.Add(party.Party);
            touched.Add(party.MemberRoster);
            touched.Add(party.PrisonRoster);
            touched.Add(party.ItemRoster);
        }
    }
}

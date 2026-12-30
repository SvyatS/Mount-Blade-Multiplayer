using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Session;
using MbMultiplayer.Trade;
using Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;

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
        private static readonly PartyPresentationDoneButtonDelegate DismissDone = Handler("DismissDoneHandler");

        // The effects of Done in the other screens.
        private static readonly PartyPresentationDoneButtonDelegate DefaultDone = Handler("DefaultDoneHandler");
        private static readonly PartyPresentationDoneButtonDelegate ClanPartyDone = Handler("ManageTroopsAndPrisonersDoneHandler");
        private static readonly PartyPresentationDoneButtonDelegate DonateGarrisonDone = Handler("DonateGarrisonDoneHandler");
        private static readonly PartyPresentationDoneButtonDelegate DonatePrisonersDone = Handler("DonatePrisonersDoneHandler");
        private static readonly PartyPresentationDoneButtonDelegate ManagePrisonersDone = Handler("ManageGarrisonDoneHandler");
        private static readonly PartyPresentationDoneButtonDelegate RansomDone = Handler("SellPrisonersDoneHandler");
        private static readonly PartyPresentationDoneButtonConditionDelegate DonationPossible =
            GameApi.Delegate<PartyPresentationDoneButtonConditionDelegate>(GameApi.Method(typeof(PartyScreenHelper), "DonateDonePossibleDelegate"));

        /// <summary>Creates the hero's party and moves the chosen soldiers there; the screen itself works on copies.</summary>
        private static readonly PartyScreenClosedDelegate CreatePartyClosed =
            GameApi.Delegate<PartyScreenClosedDelegate>(GameApi.Method(typeof(PartyScreenHelper), "OpenScreenAsCreateClanPartyForHeroPartyScreenClosed"));
        private static readonly IsTroopTransferableDelegate CreatePartyTroops =
            GameApi.Delegate<IsTroopTransferableDelegate>(GameApi.Method(typeof(PartyScreenHelper), "OpenScreenAsCreateClanPartyForHeroTroopTransferableDelegate"));

        private static PartyPresentationDoneButtonDelegate Handler(string name) =>
            GameApi.Delegate<PartyPresentationDoneButtonDelegate>(GameApi.Method(typeof(PartyScreenHelper), name));

        /// <summary>What is on the other side of the screen.</summary>
        private sealed class Target
        {
            public PartyScreenKind Kind;
            public Settlement Settlement;
            public MobileParty Party;
            public Hero Hero;
        }

        /// <summary>While replaying, "the open party screen" the game's handlers ask for.</summary>
        public static PartyState State { get; private set; }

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
                : command.Moves.Count == 0 && command.Kind != PartyScreenKind.CreateParty ? "nothing to do"
                : null;
            Target target = null;
            if (error == null) error = Find(hero, party, command, out target);
            if (error == null)
            {
                var prisoners = new List<Hero>();
                AddHeroes(party.PrisonRoster, prisoners);
                if (target.Party != null) AddHeroes(target.Party.PrisonRoster, prisoners);
                if (target.Settlement != null) AddHeroes(target.Settlement.Party.PrisonRoster, prisoners);
                PlayerContext.Scope scope = PlayerContext.Enter(hero);
                IsReplaying = true;
                try
                {
                    if ((target.Kind == PartyScreenKind.ManageGarrison || target.Kind == PartyScreenKind.DonateGarrison) && target.Settlement.Town.GarrisonParty == null)
                    {
                        target.Settlement.AddGarrisonParty(); // as the game's menu does before it opens the screen
                    }
                    error = Try(hero, party, target, command.Moves, out List<PartyMove> moves);
                    if (error == null) Run(party, target, moves, result);
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Party] Replaying {command} for {hero.StringId} failed", ex);
                    error = "error: " + ex.Message;
                }
                finally
                {
                    IsReplaying = false;
                    State = null;
                    PlayerContext.Exit(scope);
                }
                // Also after an error: part of the moves may have been made.
                Collect(hero, party, target, touched);
                touched.AddRange(prisoners);
            }
            result.Applied = error == null;
            if (error != null) result.Error = error;
            return result;
        }

        /// <summary>The conditions under which the game offers the screen; the client's copy of the world may be a moment old.</summary>
        private static string Find(Hero hero, MobileParty party, PartyScreenCommand command, out Target target)
        {
            target = new Target { Kind = command.Kind };
            switch (command.Kind)
            {
                case PartyScreenKind.Own:
                    return null;
                case PartyScreenKind.CreateParty:
                    target.Hero = hero.Clan.Heroes.Concat(hero.Clan.Companions).FirstOrDefault(h => h.StringId == command.TargetId);
                    if (target.Hero?.PartyBelongedTo != party) return $"{command.TargetId} is not in the player's party";
                    return HostClan.CannotLeadNewParty(hero, target.Hero);
                case PartyScreenKind.DonateTroops:
                case PartyScreenKind.ClanParty:
                    MobileParty other = MobileParty.All.Find(p => p.StringId == command.TargetId);
                    if (other == null || !other.IsActive || other == party) return $"no party {command.TargetId}";
                    if (other.MapEvent != null) return $"{other.StringId} is in a battle";
                    if (CoopPlayersBehavior.Current.IsPlayerHero(other.LeaderHero)) return "another player's party";
                    if (other.IsGarrison || other.IsMilitia || other.IsVillager || other.IsCaravan || other.IsPatrolParty) return $"{other.StringId} takes no troops";
                    float radius = Campaign.Current.Models.EncounterModel.GetEncounterJoiningRadius;
                    bool near = party.CurrentSettlement != null && other.CurrentSettlement == party.CurrentSettlement
                                || party.Army != null && other.Army == party.Army && other.Position.DistanceSquared(party.Position) < radius * radius;
                    if (!near) return $"{other.StringId} is not here";
                    if (command.Kind == PartyScreenKind.ClanParty ? other.ActualClan != hero.Clan : other.ActualClan == hero.Clan || other.MapFaction != party.MapFaction)
                    {
                        return $"{other.StringId} belongs to {other.ActualClan?.StringId ?? "nobody"}";
                    }
                    target.Party = other;
                    return null;
            }

            Settlement settlement = party.CurrentSettlement;
            if (settlement == null || settlement.StringId != command.TargetId) return $"the party is not in {command.TargetId}";
            target.Settlement = settlement;
            if (command.Kind == PartyScreenKind.Ransom) return settlement.IsTown ? null : "no ransom broker here";
            if (!settlement.IsFortification) return "no garrison here";
            if (settlement.MapFaction != hero.MapFaction) return "not the player's faction";
            bool manage = command.Kind == PartyScreenKind.ManageGarrison || command.Kind == PartyScreenKind.ManagePrisoners;
            return manage == (settlement.OwnerClan == hero.Clan) ? null : $"{settlement.StringId} belongs to {settlement.OwnerClan?.StringId}";
        }

        private static void AddHeroes(TroopRoster roster, List<Hero> heroes)
        {
            foreach (TroopRosterElement e in roster.GetTroopRoster())
            {
                if (e.Character.IsHero) heroes.Add(e.Character.HeroObject);
            }
        }

        /// <summary>
        /// Tries the moves on copies. A refused move refuses the command, except one that only orders the
        /// list: the party may have changed since the player opened the screen, and the order is not worth it.
        /// </summary>
        private static string Try(Hero hero, MobileParty party, Target target, List<PartyMove> wire, out List<PartyMove> moves)
        {
            moves = new List<PartyMove>(wire.Count);
            var items = new ItemRosterState(party.ItemRoster);
            try
            {
                PartyScreenLogic logic = Create(party, target, copies: true);
                foreach (PartyMove move in wire)
                {
                    string error = Make(logic, move);
                    if (error == null) moves.Add(move);
                    else if (!move.OnlyOrder) return $"{move}: {error}";
                }
                int cost = -logic.CurrentData.PartyGoldChangeAmount;
                if (cost > 0 && hero.Gold < cost) return $"not enough gold ({hero.Gold}, needs {cost})";
                return logic.IsDoneActive() ? null : logic.DoneReasonString;
            }
            finally
            {
                items.Restore();
            }
        }

        private static void Run(MobileParty party, Target target, List<PartyMove> moves, CommandResult result)
        {
            PartyScreenLogic logic = Create(party, target, copies: false);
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
            foreach (TroopRoster roster in new[] { logic.MemberRosters[0], logic.PrisonerRosters[0] }) roster.UpdateVersion();
            if (target.Kind == PartyScreenKind.CreateParty)
            {
                CreatePartyClosed(null, logic.MemberRosters[0], logic.PrisonerRosters[0], party.Party, logic.MemberRosters[1], logic.PrisonerRosters[1], false);
                target.Party = target.Hero.PartyBelongedTo;
            }
            // A clan party left without anybody is disbanded (it has no leader: leaders cannot be moved).
            if (target.Kind == PartyScreenKind.ClanParty)
            {
                PartyScreenHelper.OpenScreenAsManagePlayerClanPartyClosed(target.Party.Party, null, null, party.Party, null, null, false);
            }
        }

        private static string Make(PartyScreenLogic logic, PartyMove move)
        {
            PartyScreenLogic.PartyCommand command = PartyMoves.ToGame(move, logic, out string error);
            if (command == null) return error;
            if (!logic.ValidateCommand(command)) return "the game does not allow it";
            logic.AddCommand(command);
            return null;
        }

        /// <summary>
        /// The logic of the screen without the screen, as the game's PartyScreenHelper.OpenScreenAs* set it up;
        /// "the main party" is the remote player's (PlayerContext).
        /// </summary>
        private static PartyScreenLogic Create(MobileParty party, Target target, bool copies)
        {
            const PartyScreenLogic.TransferState yes = PartyScreenLogic.TransferState.Transferable, no = PartyScreenLogic.TransferState.NotTransferable;
            var mode = PartyScreenHelper.PartyScreenMode.Normal;
            bool donating = false;
            TroopRoster nobody = TroopRoster.CreateDummyTroopRoster(), noPrisoners = TroopRoster.CreateDummyTroopRoster();
            PartyBase dungeon = target.Settlement?.Party;
            MobileParty garrison = target.Settlement?.Town?.GarrisonParty;
            PartyScreenLogicInitializationData data;
            switch (target.Kind)
            {
                case PartyScreenKind.Own:
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainParty(nobody, noPrisoners, yes, yes, no,
                        PartyScreenHelper.TroopTransferableDelegate, mode, partyPresentationDoneButtonDelegate: DismissDone, isDismissMode: true);
                    break;
                case PartyScreenKind.ManageGarrison:
                    mode = PartyScreenHelper.PartyScreenMode.TroopsManage;
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainPartyAndOther(garrison, yes, no, yes,
                        PartyScreenHelper.ClanManageTroopTransferableDelegate, mode, partyPresentationDoneButtonDelegate: DefaultDone);
                    break;
                case PartyScreenKind.DonateGarrison:
                    donating = true;
                    mode = PartyScreenHelper.PartyScreenMode.TroopsManage;
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainParty(nobody, noPrisoners, yes, no, yes,
                        PartyScreenHelper.TroopTransferableDelegate, mode, leftPartyName: garrison.Name,
                        leftPartyMembersSizeLimit: Math.Max(garrison.Party.PartySizeLimit - garrison.Party.NumberOfAllMembers, 0),
                        partyPresentationDoneButtonDelegate: DonateGarrisonDone);
                    break;
                case PartyScreenKind.DonateTroops:
                    donating = true;
                    mode = PartyScreenHelper.PartyScreenMode.TroopsManage;
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainPartyAndOther(target.Party, yes, no, yes,
                        PartyScreenHelper.DonateModeTroopTransferableDelegate, mode, partyPresentationDoneButtonDelegate: DefaultDone,
                        partyPresentationDoneButtonConditionDelegate: DonationPossible);
                    break;
                case PartyScreenKind.ClanParty:
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainPartyAndOther(target.Party, yes, yes, yes,
                        PartyScreenHelper.ClanManageTroopAndPrisonerTransferableDelegate, mode, partyPresentationDoneButtonDelegate: ClanPartyDone);
                    break;
                case PartyScreenKind.ManagePrisoners:
                    mode = PartyScreenHelper.PartyScreenMode.PrisonerManage;
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainParty(nobody, dungeon.PrisonRoster, no, yes, no,
                        PartyScreenHelper.TroopTransferableDelegate, mode, leftPartyPrisonersSizeLimit: dungeon.PrisonerSizeLimit,
                        partyPresentationDoneButtonDelegate: ManagePrisonersDone);
                    break;
                case PartyScreenKind.DonatePrisoners:
                    donating = true;
                    mode = PartyScreenHelper.PartyScreenMode.PrisonerManage;
                    // The game's screen has "limit - number of kinds" here and compares it with everybody in
                    // the dungeon; the client's screen has done the same.
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainParty(nobody, dungeon.PrisonRoster, no, yes, no,
                        PartyScreenHelper.DonatePrisonerTransferableDelegate, mode,
                        leftPartyPrisonersSizeLimit: Math.Max(dungeon.PrisonerSizeLimit - dungeon.PrisonRoster.Count, 0),
                        partyPresentationDoneButtonDelegate: DonatePrisonersDone, partyPresentationDoneButtonConditionDelegate: DonationPossible);
                    break;
                case PartyScreenKind.Ransom:
                    mode = PartyScreenHelper.PartyScreenMode.Ransom;
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainParty(nobody, noPrisoners, no, PartyScreenLogic.TransferState.TransferableWithTrade, no,
                        PartyScreenHelper.TroopTransferableDelegate, mode, partyPresentationDoneButtonDelegate: RansomDone);
                    // Done takes the sold prisoners from the party itself, and pays for them.
                    data.RightMemberRoster = PartyMoves.Detached(data.RightMemberRoster);
                    data.RightPrisonerRoster = PartyMoves.Detached(data.RightPrisonerRoster);
                    data.DoNotApplyGoldTransactions = true;
                    break;
                case PartyScreenKind.CreateParty:
                    mode = PartyScreenHelper.PartyScreenMode.TroopsManage;
                    nobody.AddToCounts(target.Hero.CharacterObject, 1);
                    data = PartyScreenLogicInitializationData.CreateBasicInitDataWithMainParty(nobody, noPrisoners, yes, no, yes, CreatePartyTroops, mode,
                        leftPartyMembersSizeLimit: Campaign.Current.Models.PartySizeLimitModel.GetAssumedPartySizeForLordParty(target.Hero, target.Hero.Clan.MapFaction, target.Hero.Clan),
                        partyPresentationDoneButtonDelegate: ClanPartyDone, isDismissMode: true, transferHealthiesGetWoundedsFirst: true, isTroopUpgradesDisabled: true);
                    data.RightMemberRoster = party.MemberRoster.CloneRosterData();
                    data.RightPrisonerRoster = party.PrisonRoster.CloneRosterData();
                    data.RightMemberRoster.AddToCounts(target.Hero.CharacterObject, -1);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(target), target.Kind, "party screen");
            }
            if (copies)
            {
                data.LeftMemberRoster = PartyMoves.Detached(data.LeftMemberRoster);
                data.LeftPrisonerRoster = PartyMoves.Detached(data.LeftPrisonerRoster);
                data.RightMemberRoster = PartyMoves.Detached(data.RightMemberRoster);
                data.RightPrisonerRoster = PartyMoves.Detached(data.RightPrisonerRoster);
            }
            var logic = new PartyScreenLogic();
            State = new PartyState { PartyScreenLogic = logic, PartyScreenMode = mode, IsDonating = donating };
            logic.Initialize(data);
            return logic;
        }

        private static void Collect(Hero hero, MobileParty party, Target target, List<object> touched)
        {
            touched.Add(hero);
            touched.Add(hero.HeroDeveloper);
            touched.Add(party);
            touched.Add(party.Party);
            touched.Add(party.MemberRoster);
            touched.Add(party.PrisonRoster);
            touched.Add(party.ItemRoster);
            touched.Add(hero.Clan);
            if (target.Hero != null) touched.Add(target.Hero);
            foreach (MobileParty other in new[] { target.Party, target.Settlement?.Town?.GarrisonParty })
            {
                if (other == null) continue;
                touched.Add(other);
                touched.Add(other.Party);
                touched.Add(other.MemberRoster);
                touched.Add(other.PrisonRoster);
            }
            if (target.Settlement == null) return;
            touched.Add(target.Settlement);
            touched.Add(target.Settlement.Party);
            touched.Add(target.Settlement.Party.PrisonRoster);
            if (target.Settlement.Town != null) touched.Add(target.Settlement.Town);
        }
    }
}

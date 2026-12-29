using MbMultiplayer.Core.Commands;
using System;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.Core;

namespace MbMultiplayer.Screens
{
    /// <summary>The party screen's moves on the wire and in the game, and copies of rosters to try them on.</summary>
    internal static class PartyMoves
    {
        /// <summary>The wire form of a game command, or null for one that co-op does not send.</summary>
        public static PartyMove ToWire(PartyScreenLogic.PartyCommand c)
        {
            PartyMoveKind kind;
            switch (c.Code)
            {
                case PartyScreenLogic.PartyCommandCode.TransferTroop: kind = PartyMoveKind.Transfer; break;
                case PartyScreenLogic.PartyCommandCode.UpgradeTroop: kind = PartyMoveKind.Upgrade; break;
                case PartyScreenLogic.PartyCommandCode.RecruitTroop: kind = PartyMoveKind.RecruitPrisoner; break;
                case PartyScreenLogic.PartyCommandCode.ShiftTroop: kind = PartyMoveKind.Shift; break;
                case PartyScreenLogic.PartyCommandCode.SortTroops: kind = PartyMoveKind.Sort; break;
                default: return null;
            }
            return new PartyMove
            {
                Kind = kind,
                FromParty = c.RosterSide == PartyScreenLogic.PartyRosterSide.Right,
                Prisoners = c.Type == PartyScreenLogic.TroopType.Prisoner,
                TroopId = c.Character?.StringId ?? "",
                Count = Math.Max(c.TotalNumber, 0),
                Wounded = Math.Max(c.WoundedNumber, 0),
                Index = Math.Max(c.Index, -1),
                UpgradeTarget = (byte)Math.Max(c.UpgradeTarget, 0),
                SortType = (sbyte)c.SortType,
                Ascending = c.IsSortAscending,
            };
        }

        /// <summary>
        /// The game command for a move, fitted to the rosters as they are now: wounded men and places in
        /// the list may have changed since the client opened its screen. Null and a reason if it makes no sense.
        /// </summary>
        public static PartyScreenLogic.PartyCommand ToGame(PartyMove move, PartyScreenLogic logic, out string error)
        {
            error = null;
            var side = move.FromParty ? PartyScreenLogic.PartyRosterSide.Right : PartyScreenLogic.PartyRosterSide.Left;
            var type = move.Prisoners ? PartyScreenLogic.TroopType.Prisoner : PartyScreenLogic.TroopType.Member;
            var command = new PartyScreenLogic.PartyCommand();
            if (move.Kind == PartyMoveKind.Sort)
            {
                var sort = (PartyScreenLogic.TroopSortType)move.SortType;
                if (sort < PartyScreenLogic.TroopSortType.Custom || sort > PartyScreenLogic.TroopSortType.Tier) return Refuse("unknown order", out error);
                command.FillForSortTroops(side, sort, move.Ascending);
                return command;
            }

            TroopRoster roster = logic.GetRoster(side, type);
            int at = IndexOf(roster, move.TroopId);
            if (at < 0) return Refuse($"no {move.TroopId} there", out error);
            TroopRosterElement element = roster.GetElementCopyAtIndex(at);
            CharacterObject troop = element.Character;
            if (move.Kind != PartyMoveKind.Shift && (move.Count <= 0 || move.Count > element.Number)) return Refuse($"{element.Number} {move.TroopId}, not {move.Count}", out error);

            switch (move.Kind)
            {
                case PartyMoveKind.Transfer:
                    if (!logic.IsTroopTransferable(type, troop, (int)side)) return Refuse($"{move.TroopId} cannot be moved", out error);
                    int healthy = element.Number - element.WoundedNumber;
                    int wounded = Math.Min(Math.Max(move.Wounded, move.Count - healthy), Math.Min(element.WoundedNumber, move.Count));
                    command.FillForTransferTroop(side, type, troop, move.Count, wounded, Place(move.Index, logic.GetRoster(1 - side, type), !move.Prisoners && (!move.FromParty || logic.LeftPartyLeader != null)));
                    return command;
                case PartyMoveKind.Upgrade:
                    if (!move.FromParty || move.Prisoners) return Refuse("only the party's own troops can be upgraded", out error);
                    if (logic.IsTroopUpgradesDisabled) return Refuse("no upgrades in this screen", out error);
                    if (troop.IsHero || move.UpgradeTarget >= troop.UpgradeTargets.Length) return Refuse($"{move.TroopId} has no such upgrade", out error);
                    CharacterObject target = troop.UpgradeTargets[move.UpgradeTarget];
                    if (!Campaign.Current.Models.PartyTroopUpgradeModel.CanPartyUpgradeTroopToTarget(logic.RightOwnerParty, troop, target)) return Refuse($"{move.TroopId} cannot become {target.StringId}", out error);
                    if (target.UpgradeRequiresItemFromCategory != null && ItemsOf(logic.RightOwnerParty, target) < move.Count) return Refuse($"not enough {target.UpgradeRequiresItemFromCategory.StringId}", out error);
                    command.FillForUpgradeTroop(side, type, troop, move.Count, move.UpgradeTarget, Place(move.Index, roster, true));
                    return command;
                case PartyMoveKind.RecruitPrisoner:
                    if (!move.FromParty || !move.Prisoners) return Refuse("only the party's own prisoners can be recruited", out error);
                    if (logic.GetTroopRecruitableAmount(troop) < move.Count) return Refuse($"{logic.GetTroopRecruitableAmount(troop)} {move.TroopId} are ready to join, not {move.Count}", out error);
                    command.FillForRecruitTroop(side, type, troop, move.Count, Place(move.Index, logic.GetRoster(side, PartyScreenLogic.TroopType.Member), true));
                    return command;
                case PartyMoveKind.Shift:
                    if (move.Index < 0 || move.Index > roster.Count) return Refuse("no such place", out error);
                    command.FillForShiftTroop(side, type, troop, move.Index);
                    return command;
                default:
                    return Refuse("unknown move", out error);
            }
        }

        private static PartyScreenLogic.PartyCommand Refuse(string why, out string error)
        {
            error = why;
            return null;
        }

        /// <summary>A place inside the list, never before the party's leader.</summary>
        private static int Place(int index, TroopRoster roster, bool hasLeader) =>
            index < (hasLeader ? 1 : 0) || index >= roster.Count ? -1 : index;

        private static int ItemsOf(PartyBase party, CharacterObject upgrade)
        {
            int n = 0;
            foreach (ItemRosterElement e in party.ItemRoster)
            {
                if (e.EquipmentElement.Item?.ItemCategory == upgrade.UpgradeRequiresItemFromCategory) n += e.Amount;
            }
            return n;
        }

        private static int IndexOf(TroopRoster roster, string troopId)
        {
            for (int i = 0; i < roster.Count; i++)
            {
                if (roster.GetCharacterAtIndex(i)?.StringId == troopId) return i;
            }
            return -1;
        }

        /// <summary>
        /// A copy without an owner: moving a hero in or out of an owned roster changes the hero's party.
        /// Unlike TroopRoster.CloneRosterData it keeps the troops' experience.
        /// </summary>
        public static TroopRoster Detached(TroopRoster roster)
        {
            TroopRoster copy = TroopRoster.CreateDummyTroopRoster();
            for (int i = 0; i < roster.Count; i++)
            {
                TroopRosterElement e = roster.GetElementCopyAtIndex(i);
                if (e.Character != null && e.Number > 0) copy.AddToCounts(e.Character, e.Number, false, e.WoundedNumber, e.Xp);
            }
            return copy;
        }

        /// <summary>Changes when anything in the screen's rosters does, their order included.</summary>
        public static long Fingerprint(PartyScreenLogic logic)
        {
            long hash = 17;
            unchecked
            {
                foreach (TroopRoster[] rosters in new[] { logic.MemberRosters, logic.PrisonerRosters })
                {
                    foreach (TroopRoster roster in rosters)
                    {
                        hash = hash * 31 + 7;
                        for (int i = 0; i < roster.Count; i++)
                        {
                            TroopRosterElement e = roster.GetElementCopyAtIndex(i);
                            if (e.Number == 0) continue; // emptied, removed when the screen closes
                            hash = ((hash * 1000003 + e.Character.Id.InternalValue) * 1000003 + e.Number) * 1000003 + e.WoundedNumber;
                            hash = hash * 1000003 + e.Xp;
                        }
                    }
                }
            }
            return hash;
        }
    }
}

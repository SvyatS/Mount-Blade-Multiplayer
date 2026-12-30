using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection;
using TaleWorlds.Core;
using TaleWorlds.Localization;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Host side of the clan screen (M2.6d, M2.6e): carries out a remote player's order as the game's screen
    /// does (ClanPartiesVM, ClanFiefsVM, ClanMembersVM), after its checks, run as that player (PlayerContext).
    /// </summary>
    internal static class HostClan
    {
        public static CommandResult Apply(RemotePlayer player, ClanCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.ClanCommand, Sequence = command.Sequence };
            Hero leader = CoopPlayersBehavior.FindHeroById(player.HeroId);
            string error = leader?.Clan == null || leader.Clan.Leader != leader ? "the player leads no clan" : null;
            if (error == null)
            {
                PlayerContext.Scope scope = PlayerContext.Enter(leader);
                try
                {
                    error = Carry(leader, command, touched);
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Clan] {command} for {leader.StringId} failed", ex);
                    error = "error: " + ex.Message;
                }
                finally
                {
                    PlayerContext.Exit(scope);
                }
                touched.Add(leader);
                touched.Add(leader.Clan);
            }
            result.Applied = error == null;
            result.Error = error ?? "";
            return result;
        }

        private static int PartyGold => Campaign.Current.Models.ClanFinanceModel.PartyGoldLowerThreshold;

        private static string Carry(Hero leader, ClanCommand command, List<object> touched)
        {
            Clan clan = leader.Clan;
            Hero hero = null;
            if (command.HeroId.Length > 0)
            {
                hero = clan.Heroes.Concat(clan.Companions).FirstOrDefault(h => h.StringId == command.HeroId);
                if (hero == null || !hero.IsAlive || hero.IsDisabled || hero.IsChild) return $"{command.HeroId} is not a hero of the player's clan";
                Touch(hero, touched);
            }
            TextObject reason;
            switch (command.Order)
            {
                case ClanOrder.AssignRole:
                {
                    MobileParty party = PartyOf(clan, command.TargetId);
                    if (party == null) return $"{command.TargetId} is not a party of the clan";
                    if (hero != null && (hero.PartyBelongedTo != party || !hero.CanBeGovernorOrHavePartyRole())) return $"{hero.StringId} cannot take a role in {party.StringId}";
                    var role = (PartyRole)command.Value;
                    if (!Roles.Contains(role)) return $"unknown role {command.Value}";
                    party.SetHeroPartyRole(hero, role);
                    touched.Add(party);
                    return null;
                }
                case ClanOrder.CreateParty:
                {
                    string error = hero == null ? "no hero" : CannotLeadNewParty(leader, hero);
                    if (error != null) return error;
                    if (hero.PartyBelongedTo != null) return $"{hero.StringId} is in the player's party"; // PartyScreenKind.CreateParty
                    int missing = PartyGold - hero.Gold;
                    MobileParty party = MobilePartyHelper.CreateNewClanMobileParty(hero, clan);
                    if (missing > 0) GiveGoldAction.ApplyBetweenCharacters(leader, hero, missing);
                    party.SetMoveModeHold();
                    Touch(party, touched);
                    return null;
                }
                case ClanOrder.ChangeLeader:
                {
                    MobileParty party = PartyOf(clan, command.TargetId);
                    if (party == null || party == MobileParty.MainParty || !party.IsLordParty && !party.IsCaravan) return $"{command.TargetId} is not a party of the clan";
                    if (hero == null || hero == leader || hero == party.LeaderHero || !hero.CanLeadParty()) return "no such leader";
                    if (!FactionHelper.IsMainClanMemberAvailableForPartyLeaderChange(hero, isSend: true, party, out reason)) return reason.ToString();
                    Hero old = party.LeaderHero;
                    if (old != null)
                    {
                        Touch(old, touched);
                        TeleportHeroAction.ApplyDelayedTeleportToParty(old, MobileParty.MainParty);
                    }
                    TeleportHeroAction.ApplyDelayedTeleportToPartyAsPartyLeader(hero, party);
                    if (hero.Gold < PartyGold) GiveGoldAction.ApplyBetweenCharacters(leader, hero, PartyGold - hero.Gold);
                    Touch(party, touched);
                    return null;
                }
                case ClanOrder.DisbandParty:
                {
                    MobileParty party = PartyOf(clan, command.TargetId);
                    if (party == null || party == MobileParty.MainParty || !party.IsLordParty && !party.IsCaravan) return $"{command.TargetId} is not a party of the clan";
                    if (party.IsDisbanding) return "it is already being disbanded";
                    if (party.MapEvent != null || party.SiegeEvent != null) return "the party is in a battle";
                    if (party.Army != null) return "the party is in an army";
                    Hero old = party.LeaderHero;
                    if (old != null)
                    {
                        Touch(old, touched);
                        party.RemovePartyLeader();
                        MakeHeroFugitiveAction.Apply(old);
                    }
                    DisbandPartyAction.StartDisband(party);
                    Touch(party, touched);
                    return null;
                }
                case ClanOrder.WageLimit:
                {
                    MobileParty party = PartyOf(clan, command.TargetId) ?? clan.Settlements.Select(s => s.Town?.GarrisonParty).FirstOrDefault(p => p != null && p.StringId == command.TargetId);
                    if (party == null) return $"{command.TargetId} is not a party of the clan";
                    int max = Campaign.Current.Models.PartyWageModel.MaxWagePaymentLimit;
                    if (command.Value < 0 || command.Value > max) return $"a limit of {command.Value}";
                    party.SetWagePaymentLimit(command.Value);
                    touched.Add(party);
                    touched.Add(party.PartyComponent);
                    return null;
                }
                case ClanOrder.PartyOption:
                {
                    if (hero == null || command.Value < 0 || command.Value >= ClanCommand.PartyOptions * 2) return $"option {command.Value}";
                    bool allowed = command.Value % 2 == 1;
                    switch (command.Value / 2)
                    {
                        case 0: hero.CanJoinArmy = allowed; break;
                        case 1: hero.CanRaid = allowed; break;
                        case 2: hero.CanDonateTroopsToGarrison = allowed; break;
                        case 3: hero.CanHaveFleet = allowed; break;
                    }
                    return null;
                }
                case ClanOrder.AssignGovernor:
                {
                    Settlement settlement = clan.Settlements.FirstOrDefault(s => s.StringId == command.TargetId);
                    if (settlement?.Town == null || settlement.Town.OwnerClan != clan) return $"{command.TargetId} does not belong to the clan";
                    if (settlement.Town.Governor != null) Touch(settlement.Town.Governor, touched);
                    touched.Add(settlement.Town);
                    if (hero == null)
                    {
                        ChangeGovernorAction.RemoveGovernorOfIfExists(settlement.Town);
                        return null;
                    }
                    if (!hero.CanBeGovernorOrHavePartyRole()) return $"{hero.StringId} cannot govern";
                    if (!FactionHelper.IsMainClanMemberAvailableForSendingSettlementAsGovernor(hero, hero.GovernorOf?.Settlement, out reason)) return reason.ToString();
                    ChangeGovernorAction.Apply(settlement.Town, hero);
                    return null;
                }
                case ClanOrder.SendToSettlement:
                {
                    Settlement settlement = clan.Settlements.FirstOrDefault(s => s.StringId == command.TargetId);
                    if (settlement == null) return $"{command.TargetId} does not belong to the clan";
                    if (hero == null || hero == leader) return "no hero to send";
                    if (!FactionHelper.IsMainClanMemberAvailableForSendingSettlement(hero, settlement, out reason)) return reason.ToString();
                    TeleportHeroAction.ApplyDelayedTeleportToSettlement(hero, settlement);
                    return null;
                }
                case ClanOrder.Recall:
                    if (hero == null || hero == leader) return "no hero to recall";
                    if (leader.PartyBelongedTo == null || leader.PartyBelongedTo.LeaderHero != leader) return "the player leads no party";
                    if (!FactionHelper.IsMainClanMemberAvailableForRecall(hero, MobileParty.MainParty, out reason)) return reason.ToString();
                    TeleportHeroAction.ApplyDelayedTeleportToParty(hero, MobileParty.MainParty);
                    return null;
                case ClanOrder.RenameClan:
                {
                    Tuple<bool, string> allowed = FactionHelper.IsClanNameApplicable(command.Text);
                    if (!allowed.Item1) return allowed.Item2;
                    TextObject name = GameTexts.FindText("str_generic_clan_name");
                    name.SetTextVariable("CLAN_NAME", new TextObject(command.Text));
                    clan.ChangeClanName(name, name);
                    return null;
                }
                case ClanOrder.RenameHero:
                {
                    if (hero == null) return "no hero";
                    Tuple<bool, string> allowed = CampaignUIHelper.IsStringApplicableForHeroName(command.Text);
                    if (!allowed.Item1) return allowed.Item2;
                    TextObject first = GameTexts.FindText("str_generic_character_firstname"), full = GameTexts.FindText("str_generic_character_name");
                    first.SetTextVariable("CHARACTER_FIRSTNAME", new TextObject(command.Text));
                    first.SetTextVariable("CHARACTER_GENDER", hero.IsFemale ? 1 : 0);
                    full.SetTextVariable("CHARACTER_NAME", new TextObject(command.Text));
                    full.SetTextVariable("CHARACTER_GENDER", hero.IsFemale ? 1 : 0);
                    hero.SetName(full, first);
                    Army army = hero.PartyBelongedTo?.Army;
                    if (army != null && army.LeaderParty.Owner == hero) army.UpdateName();
                    return null;
                }
                default:
                    return $"unknown order {command.Order}";
            }
        }

        private static readonly PartyRole[] Roles =
        {
            PartyRole.Quartermaster, PartyRole.Scout, PartyRole.Surgeon, PartyRole.Engineer, PartyRole.FirstMate, PartyRole.Navigator,
        };

        /// <summary>
        /// The conditions of the clan screen for a new party of <paramref name="hero"/> (ClanPartiesVM:
        /// GetCanCreateNewParty, GetNewPartyLeaderCandidates); null if it may be formed. Run as the player.
        /// </summary>
        public static string CannotLeadNewParty(Hero leader, Hero hero)
        {
            Clan clan = leader.Clan;
            if (hero == leader || hero.IsChild || !hero.IsActive || !hero.CanLeadParty() || !hero.CanBeGovernorOrHavePartyRole()) return $"{hero.StringId} cannot lead a party now";
            if (hero.PartyBelongedToAsPrisoner != null) return $"{hero.StringId} is a prisoner";
            if (hero.PartyBelongedTo != null && hero.PartyBelongedTo != leader.PartyBelongedTo) return $"{hero.StringId} is in another party";
            if (hero.GovernorOf != null) return $"{hero.StringId} is a governor";
            if (clan.WarPartyComponents.Count >= clan.WarPartyLimit) return "the clan has no room for another party";
            if (PartyGold - hero.Gold > leader.Gold) return "not enough gold";
            MobileParty own = leader.PartyBelongedTo;
            if (own != null && (own.IsCurrentlyAtSea || own.MapEvent != null)) return "not at sea or in a battle";
            return null;
        }

        private static MobileParty PartyOf(Clan clan, string id) =>
            MobileParty.All.FirstOrDefault(p => p.StringId == id && p.IsActive && p.ActualClan == clan && !p.IsGarrison && !p.IsMilitia && !p.IsVillager && !p.IsPatrolParty);

        private static void Touch(Hero hero, List<object> touched)
        {
            touched.Add(hero);
            if (hero.PartyBelongedTo != null) Touch(hero.PartyBelongedTo, touched);
            if (hero.GovernorOf != null) touched.Add(hero.GovernorOf);
        }

        private static void Touch(MobileParty party, List<object> touched)
        {
            touched.Add(party);
            touched.Add(party.Party);
            touched.Add(party.MemberRoster);
            touched.Add(party.PrisonRoster);
        }
    }
}

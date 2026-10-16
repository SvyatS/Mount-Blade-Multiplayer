using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.ComponentInterfaces;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Localization;

namespace MbMultiplayer.Armies
{
    /// <summary>
    /// Host side of the army management screen (M2.1b): repeats what the screen's Done
    /// (ArmyManagementVM.ExecuteDone) does for the main party, as the remote player (PlayerContext):
    /// cohesion boost, creating the army, calling the parties in the cart and paying for them,
    /// releasing parties, or disbanding the army. The checks are the screen's own: the game's
    /// eligibility rules run as the player, plus co-op ones (another player's party cannot be called).
    /// </summary>
    internal static class HostArmy
    {
        private const int CohesionBoostAmount = 10; // ArmyManagementVM._cohesionBoostAmount
        private const int MaxBoosts = 10;

        public static CommandResult Apply(RemotePlayer player, ArmyCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.ArmyCommand, Sequence = command.Sequence };
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            string error = party == null || party.LeaderHero != hero ? "the player leads no party" : null;
            if (error == null)
            {
                PlayerContext.Scope scope = PlayerContext.Enter(hero);
                try
                {
                    error = command.Disband ? Disband(party, touched, result) : Manage(hero, party, command, touched, result);
                }
                finally
                {
                    PlayerContext.Exit(scope);
                }
            }
            result.Applied = error == null;
            if (error != null) result.Error = error;
            return result;
        }

        /// <summary>The player's own party taken out of their army: the game disbands it (Army.OnRemovePartyInternal).</summary>
        private static string Disband(MobileParty party, List<object> touched, CommandResult result)
        {
            Army army = party.Army;
            if (army == null) return "no army to disband";
            if (army.LeaderParty != party) return "the party is in someone else's army";
            if (party.MapEvent != null || party.SiegeEvent != null) return "cannot disband the army right now";
            Touch(army, touched);
            party.Army = null;
            result.Count = 1;
            return null;
        }

        /// <summary>Runs as the player: MobileParty.MainParty and Hero.MainHero are theirs.</summary>
        private static string Manage(Hero hero, MobileParty party, ArmyCommand command, List<object> touched, CommandResult result)
        {
            ArmyManagementCalculationModel model = Campaign.Current.Models.ArmyManagementCalculationModel;
            Army army = party.Army;
            if (army != null && army.LeaderParty != party) return "the party is in someone else's army";
            Kingdom kingdom = party.MapFaction as Kingdom;
            if (kingdom == null) return "the player is not in a kingdom";
            if (hero.Clan.IsUnderMercenaryService) return "mercenaries cannot create or manage armies";
            if (hero.IsPrisoner || party.MapEvent != null || party.SiegeEvent != null || party.IsCurrentlyAtSea || party.IsInRaftState)
            {
                return "the party cannot manage an army right now";
            }

            // The cart: parties to call (those already in the army only stay) and parties to release.
            var calls = new List<MobileParty>();
            var stay = new List<MobileParty>();
            foreach (string id in command.CallPartyIds)
            {
                MobileParty p = Find(id);
                if (p == null || p == party) return $"unknown party {id}";
                if (army != null && p.Army == army)
                {
                    stay.Add(p);
                    continue;
                }
                string why = Ineligible(p, hero, model);
                if (why != null) return $"{p.Name} ({id}) cannot be called: {why}";
                if (!calls.Contains(p)) calls.Add(p);
            }
            var releases = new List<MobileParty>();
            foreach (string id in command.ReleasePartyIds)
            {
                MobileParty p = Find(id);
                if (p != null && p != party && army != null && army.Parties.Contains(p)) releases.Add(p);
            }
            if (army == null && calls.Count == 0) return "an army needs more than one party";
            if (command.CohesionBoosts > MaxBoosts) return "too many cohesion boosts";
            if (command.CohesionBoosts > 0 && army == null) return "no army to boost";

            // Costs as the screen shows them: each new party's call cost, each boost at the price of
            // the army as it was when the screen opened.
            int partyCost = 0;
            foreach (MobileParty p in calls)
            {
                int cost = model.CalculatePartyInfluenceCost(party, p);
                partyCost += cost;
                ModLog.Info($"[Army] {p.StringId}: cost {cost} (relation {hero.GetRelation(p.LeaderHero)}, size {p.PartySizeRatio:F2}, " +
                            $"strength {p.Party.EstimatedStrength:F0}, {Math.Sqrt(p.Position.DistanceSquared(party.Position)):F1} away)");
            }
            int boostCost = army == null ? 0 : command.CohesionBoosts * model.GetCohesionBoostInfluenceCost(army, CohesionBoostAmount);
            if (partyCost + boostCost > hero.Clan.Influence)
            {
                return $"not enough influence ({hero.Clan.Influence:F0}, needs {partyCost + boostCost})";
            }

            // As ArmyManagementVM.ExecuteDone, in its order.
            int spent = 0;
            if (army != null)
            {
                Touch(army, touched);
                int cohesion = (int)army.Cohesion;
                int newCohesion = Math.Min(cohesion + command.CohesionBoosts * CohesionBoostAmount, 100);
                foreach (MobileParty p in calls) newCohesion = model.CalculateNewCohesion(army, p.Party, newCohesion, 1);
                if (newCohesion > cohesion && hero.Clan.Influence >= boostCost)
                {
                    army.BoostCohesionWithInfluence(newCohesion - cohesion, boostCost);
                    spent += boostCost;
                }
            }
            if (calls.Count + stay.Count > 0)
            {
                if (army == null)
                {
                    kingdom.CreateArmy(hero, hero.HomeSettlement, Army.ArmyTypes.Defender);
                    army = party.Army;
                    if (army == null) return "the game did not create the army";
                    ModLog.Info($"[Army] {hero.StringId} created {army.Name}");
                }
                foreach (MobileParty p in calls)
                {
                    p.Army = army;
                    touched.Add(p);
                }
                ChangeClanInfluenceAction.Apply(hero.Clan, -partyCost);
                spent += partyCost;
            }
            foreach (MobileParty p in releases)
            {
                if (army != null && army.Parties.Contains(p)) p.Army = null;
                touched.Add(p);
            }
            if (army != null && releases.Count > 0 && army.Parties.Count <= 1)
            {
                // Nobody left but the leader: as the settlement overlay's dismiss does.
                DisbandArmyAction.ApplyByNotEnoughParty(army);
            }
            if (army != null) Touch(army, touched);
            touched.Add(hero.Clan);
            result.Total = spent;
            result.Count = calls.Count + releases.Count;
            return null;
        }

        /// <summary>The screen's eligibility (ArmyManagementItemVM.UpdateEligibility), as the player, plus co-op rules.</summary>
        private static string Ineligible(MobileParty p, Hero hero, ArmyManagementCalculationModel model)
        {
            if (!p.IsActive || p.LeaderHero == null || p.LeaderHero == hero || p.IsCaravan || p.MapFaction != hero.MapFaction)
            {
                return "not a lord's party of the player's kingdom";
            }
            if (CoopPlayersBehavior.Current?.IsPlayerHero(p.LeaderHero) == true) return "another player's party";
            if (!model.CheckPartyEligibility(p, out TextObject why)) return why?.ToString() ?? "not eligible";
            return null;
        }

        private static MobileParty Find(string id) => Campaign.Current.CampaignObjectManager.Find<MobileParty>(id);

        private static void Touch(Army army, List<object> touched)
        {
            touched.Add(army);
            touched.Add(army.LeaderParty);
            touched.AddRange(army.Parties);
            if (army.Kingdom != null) touched.Add(army.Kingdom);
        }
    }
}

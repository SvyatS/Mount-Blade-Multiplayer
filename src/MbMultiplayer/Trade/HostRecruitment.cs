using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Session;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.ComponentInterfaces;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Localization;

namespace MbMultiplayer.Trade
{
    /// <summary>
    /// Host side of the recruitment screen (M2.5c): hires the volunteers a remote player chose, with
    /// the checks the screen makes for the main party (settlement access, relation with the notable,
    /// the slot still holding that troop, gold) and its effects (RecruitmentVM.OnDone), run as that
    /// player (PlayerContext) so recruitment XP and perks go to the player's hero and party.
    /// </summary>
    internal static class HostRecruitment
    {
        public static CommandResult Apply(RemotePlayer player, RecruitCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.RecruitCommand, Sequence = command.Sequence };
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            string error = party == null || party.LeaderHero != hero ? "the player leads no party"
                : party.MapEvent != null ? "the party is in a battle"
                : party.CurrentSettlement == null ? "the party is not in a settlement"
                : party.CurrentSettlement.StringId != command.SettlementId ? $"the party is in {party.CurrentSettlement.StringId}"
                : command.Volunteers.Count == 0 ? "nothing to do"
                : null;

            if (error == null)
            {
                PlayerContext.Scope scope = PlayerContext.Enter(hero);
                try
                {
                    error = Hire(hero, party, party.CurrentSettlement, command, touched, result, out string skipped);
                    if (error == null) result.Error = skipped;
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

        /// <summary>
        /// Runs as the player: Hero.MainHero and MobileParty.MainParty are theirs. A slot taken meanwhile
        /// (AI lords recruit in the same town while the screen is open) is skipped, not fatal.
        /// </summary>
        private static string Hire(Hero hero, MobileParty party, Settlement settlement, RecruitCommand command, List<object> touched,
                                   CommandResult result, out string skipped)
        {
            skipped = "";
            int total = 0;
            var missing = new List<string>();
            if (!Campaign.Current.Models.SettlementAccessModel.CanMainHeroDoSettlementAction(
                    settlement, SettlementAccessModel.SettlementAction.RecruitTroops, out _, out TextObject reason))
            {
                return "recruiting is not allowed here: " + reason;
            }

            var hires = new List<(Hero Notable, int Index, CharacterObject Troop)>();
            var taken = new HashSet<(Hero, int)>();
            foreach (Volunteer v in command.Volunteers)
            {
                Hero notable = Campaign.Current.CampaignObjectManager.Find<Hero>(v.NotableId);
                if (notable == null || !notable.IsAlive || !settlement.Notables.Contains(notable) || !notable.CanHaveRecruits)
                {
                    return $"{v.NotableId} has no volunteers here";
                }
                if (v.Index >= notable.VolunteerTypes.Length || !taken.Add((notable, v.Index))) return $"bad slot {v}";
                CharacterObject troop = notable.VolunteerTypes[v.Index];
                if (troop == null || troop.StringId != v.TroopId)
                {
                    missing.Add($"{v} (now {troop?.StringId ?? "empty"})");
                    continue;
                }
                if (!HeroHelper.HeroCanRecruitFromHero(hero, notable, v.Index)) return $"{v}: not enough relation";
                total += Campaign.Current.Models.PartyWageModel.GetTroopRecruitmentCost(troop, hero).RoundedResultNumber;
                hires.Add((notable, v.Index, troop));
            }
            if (missing.Count > 0) skipped = "no longer available: " + string.Join(", ", missing);
            if (hires.Count == 0) return skipped;
            if (hero.Gold < total) return $"not enough gold ({hero.Gold}, needs {total})";
            result.Total = total;
            result.Count = hires.Count;

            // As RecruitmentVM.OnDone.
            foreach ((Hero notable, int index, CharacterObject troop) in hires)
            {
                notable.VolunteerTypes[index] = null;
                party.MemberRoster.AddToCounts(troop, 1);
                CampaignEventDispatcher.Instance.OnUnitRecruited(troop, 1);
                touched.Add(notable);
            }
            GiveGoldAction.ApplyBetweenCharacters(hero, null, total, disableNotification: true);
            touched.Add(hero);
            touched.Add(hero.HeroDeveloper);
            touched.Add(party);
            touched.Add(party.MemberRoster);
            return null;
        }
    }
}

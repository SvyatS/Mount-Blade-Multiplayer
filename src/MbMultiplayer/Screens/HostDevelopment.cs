using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Extensions;
using TaleWorlds.Core;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Host side of the character screen (M2.6c): checks a remote player's choices as the screen does and
    /// applies them in its order (perks, attributes, focus), run as that player (PlayerContext). Either
    /// every hero's choices are valid or nothing is changed.
    /// </summary>
    internal static class HostDevelopment
    {
        private sealed class Plan
        {
            public Hero Hero;
            public readonly List<PerkObject> Perks = new List<PerkObject>();
            public readonly List<(CharacterAttribute Attribute, int Points)> Attributes = new List<(CharacterAttribute, int)>();
            public readonly List<(SkillObject Skill, int Points)> Focus = new List<(SkillObject, int)>();
        }

        public static CommandResult Apply(RemotePlayer player, DevelopmentCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.DevelopmentCommand, Sequence = command.Sequence };
            Hero leader = CoopPlayersBehavior.FindHeroById(player.HeroId);
            string error = leader?.Clan == null ? "the player has no clan" : command.Heroes.Count == 0 ? "nothing to do" : null;
            var plans = new List<Plan>();
            foreach (HeroDevelopment wanted in command.Heroes)
            {
                if (error != null) break;
                error = Check(leader, wanted, out Plan plan);
                if (plans.Any(p => p.Hero == plan?.Hero)) error = $"{wanted.HeroId} listed twice";
                plans.Add(plan);
            }

            if (error == null)
            {
                PlayerContext.Scope scope = PlayerContext.Enter(leader);
                try
                {
                    foreach (Plan plan in plans) Carry(plan, result);
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Development] {command} for {leader.StringId} failed", ex);
                    error = "error: " + ex.Message;
                }
                finally
                {
                    PlayerContext.Exit(scope);
                }
                foreach (Plan plan in plans)
                {
                    touched.Add(plan.Hero);
                    touched.Add(plan.Hero.HeroDeveloper);
                    if (plan.Hero.PartyBelongedTo != null) touched.Add(plan.Hero.PartyBelongedTo);
                }
            }
            result.Applied = error == null;
            result.Error = error ?? "";
            return result;
        }

        private static string Check(Hero player, HeroDevelopment wanted, out Plan plan)
        {
            plan = null;
            // The heroes the screen lists: grown-up members and companions of the player's clan.
            Hero hero = player.Clan.Heroes.Concat(player.Clan.Companions).FirstOrDefault(h => h.StringId == wanted.HeroId);
            if (hero == null || !hero.IsAlive || hero.IsChild || hero.HeroState == Hero.CharacterStates.Disabled) return $"{wanted.HeroId} is not a hero of the player's clan";
            if (hero != player && RemotePlayers.IsRemoteHero(hero) || CoopPlayersBehavior.Current.FindHero(LocalPlayer.PlayerId) == hero) return $"{wanted.HeroId} is another player";
            HeroDeveloper developer = hero.HeroDeveloper;
            var model = Campaign.Current.Models.CharacterDevelopmentModel;
            plan = new Plan { Hero = hero };

            foreach (string id in wanted.Perks)
            {
                PerkObject perk = PerkObject.All.FirstOrDefault(p => p.StringId == id);
                if (perk == null) return $"unknown perk {id}";
                if (Has(plan, perk) || perk.AlternativePerk != null && Has(plan, perk.AlternativePerk)) return $"{hero.StringId} has already chosen {id} or its alternative";
                if (hero.GetSkillValue(perk.Skill) < perk.RequiredSkillValue) return $"{hero.StringId} needs {perk.RequiredSkillValue} {perk.Skill.StringId} for {id}";
                PerkObject below = PerkObject.All.Where(p => p.Skill == perk.Skill && p.RequiredSkillValue < perk.RequiredSkillValue)
                    .OrderByDescending(p => p.RequiredSkillValue).FirstOrDefault();
                if (below != null && !Has(plan, below) && (below.AlternativePerk == null || !Has(plan, below.AlternativePerk))) return $"{id} comes after {below.StringId}";
                plan.Perks.Add(perk);
            }

            if (wanted.AttributePoints > developer.UnspentAttributePoints) return $"{hero.StringId} has {developer.UnspentAttributePoints} attribute points, not {wanted.AttributePoints}";
            foreach (KeyValuePair<string, int> p in wanted.Attributes)
            {
                CharacterAttribute attribute = Attributes.All.FirstOrDefault(a => a.StringId == p.Key);
                if (attribute == null) return $"unknown attribute {p.Key}";
                if (hero.GetAttributeValue(attribute) + p.Value > model.MaxAttribute) return $"{p.Key} of {hero.StringId} would be over the limit";
                plan.Attributes.Add((attribute, p.Value));
            }

            if (wanted.FocusPoints > developer.UnspentFocusPoints) return $"{hero.StringId} has {developer.UnspentFocusPoints} focus points, not {wanted.FocusPoints}";
            foreach (KeyValuePair<string, int> p in wanted.Focus)
            {
                SkillObject skill = Skills.All.FirstOrDefault(s => s.StringId == p.Key);
                if (skill == null) return $"unknown skill {p.Key}";
                if (developer.GetFocus(skill) + p.Value > model.MaxFocusPerSkill) return $"focus in {p.Key} of {hero.StringId} would be over the limit";
                plan.Focus.Add((skill, p.Value));
            }
            return null;
        }

        private static bool Has(Plan plan, PerkObject perk) => plan.Hero.GetPerkValue(perk) || plan.Perks.Contains(perk);

        /// <summary>
        /// Some perks add an attribute or focus point themselves, so a limit may be reached before every
        /// chosen point is used; such a point stays unspent.
        /// </summary>
        private static void Carry(Plan plan, CommandResult result)
        {
            HeroDeveloper developer = plan.Hero.HeroDeveloper;
            foreach (PerkObject perk in plan.Perks)
            {
                developer.AddPerk(perk);
                result.Count++;
            }
            foreach ((CharacterAttribute attribute, int points) in plan.Attributes)
            {
                for (int i = 0; i < points; i++) developer.AddAttribute(attribute, 1);
                result.Count += points;
            }
            foreach ((SkillObject skill, int points) in plan.Focus)
            {
                for (int i = 0; i < points && developer.CanAddFocusToSkill(skill); i++)
                {
                    developer.AddFocus(skill, 1);
                    result.Count++;
                }
            }
        }
    }
}

using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Reflection;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.ViewModelCollection.CharacterDeveloper;
using TaleWorlds.CampaignSystem.ViewModelCollection.CharacterDeveloper.PerkSelection;
using TaleWorlds.Library;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Client side of the character screen (M2.6c). The screen keeps the player's choices to itself until
    /// it applies them (CharacterDeveloperVM.ApplyAllChanges); on a client that sends them to the host
    /// instead (HostDevelopment), and the developed heroes arrive through replication.
    /// </summary>
    [UsesGameApi]
    internal static class ClientDevelopment
    {
        private static readonly FieldInfo SelectedPerks = GameApi.Field(typeof(PerkSelectionVM), "_selectedPerks");
        private static readonly FieldInfo InitialAttribute = GameApi.Field(typeof(CharacterAttributeItemVM), "_initialAttValue");
        private static readonly FieldInfo InitialFocus = GameApi.Field(typeof(SkillVM), "_orgFocusAmount");

        private static Action<IMessage> _send;
        private static uint _sequence;

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            LastResult = null;
        }

        /// <summary>The host's answer to the last command (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        /// <summary>Replaces CharacterDeveloperVM.ApplyAllChanges on a client.</summary>
        public static void Apply(CharacterDeveloperVM screen)
        {
            var command = new DevelopmentCommand { Sequence = _sequence + 1 };
            foreach (CharacterDeveloperHeroItemVM item in screen.HeroList)
            {
                HeroDevelopment hero = Read(item);
                if (!hero.IsEmpty) command.Heroes.Add(hero);
                // Applied twice (Done, then the screen being replaced), it must not be sent twice.
                item.ResetChanges(isCancel: true);
            }
            if (command.Heroes.Count == 0) return;
            _sequence++;
            ModLog.Info($"[Development] -> host: {command}");
            _send?.Invoke(command);
        }

        private static HeroDevelopment Read(CharacterDeveloperHeroItemVM item)
        {
            var hero = new HeroDevelopment { HeroId = item.Hero.StringId };
            foreach (PerkObject perk in (List<PerkObject>)SelectedPerks.GetValue(item.PerkSelection)) hero.Perks.Add(perk.StringId);
            foreach (CharacterAttributeItemVM attribute in item.Attributes)
            {
                int added = attribute.AttributeValue - (int)InitialAttribute.GetValue(attribute);
                if (added > 0) hero.Attributes[attribute.AttributeType.StringId] = added;
            }
            foreach (SkillVM skill in item.Skills)
            {
                int added = skill.CurrentFocusLevel - (int)InitialFocus.GetValue(skill);
                if (added > 0) hero.Focus[skill.Skill.StringId] = added;
            }
            return hero;
        }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            ModLog.Info($"[Development] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the character changes: " + result.Error));
        }
    }
}

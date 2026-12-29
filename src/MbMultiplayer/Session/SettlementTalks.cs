using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Locations;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Client side: the people in the settlement the player is in, and talking to them from its menu
    /// (M2.6a). The game puts heroes into a settlement's locations when somebody enters or leaves it;
    /// those events belong to the simulation, which a client does not run, so the same game code is
    /// called here. The conversation itself is the client's own; lines that change the world go to the
    /// host (Conversations).
    /// </summary>
    [UsesGameApi]
    internal static class SettlementTalks
    {
        private const double RefreshSeconds = 2;

        private static readonly MethodInfo RefreshAll = GameApi.Method(typeof(HeroAgentSpawnCampaignBehavior), "RefreshLocationOfHeroesForPlayersCurrentSettlement");
        private static readonly MethodInfo RefreshOne = GameApi.Method(typeof(HeroAgentSpawnCampaignBehavior), "RefreshLocationOfHeroForSettlement");

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double _next;
        private static bool _menuChanged;
        private static int _errors;

        /// <summary>While the settlement's menu is open: heroes come and go, and so do parties.</summary>
        public static void Tick(Settlement settlement)
        {
            double now = Clock.Elapsed.TotalSeconds;
            if (now < _next) return;
            Refresh(settlement);
            if (_menuChanged)
            {
                // Its options depend on what the host has just changed (ransom offers, room in a dungeon).
                _menuChanged = false;
                Campaign.Current.CurrentMenuContext?.Refresh();
            }
            // The game does this every campaign hour: the overlay's numbers, people and parties.
            Campaign.Current.CurrentMenuContext?.OnHourlyTick();
        }

        /// <summary>The host has made a change the open menu may show; the replicated state follows its answer.</summary>
        public static void MenuChanged()
        {
            _menuChanged = true;
            _next = Clock.Elapsed.TotalSeconds + 1;
        }

        public static void Refresh(Settlement settlement)
        {
            _next = Clock.Elapsed.TotalSeconds + RefreshSeconds;
            HeroAgentSpawnCampaignBehavior behavior = Campaign.Current.GetCampaignBehavior<HeroAgentSpawnCampaignBehavior>();
            if (behavior == null || LocationComplex.Current == null || LocationComplex.Current != settlement.LocationComplex || _errors >= 5) return;
            try
            {
                foreach (Hero gone in People(settlement).Where(h => h.CurrentSettlement != settlement || h.IsDead).ToList())
                {
                    RefreshOne.Invoke(behavior, new object[] { gone, settlement });
                }
                RefreshAll.Invoke(behavior, null);
            }
            catch (Exception ex)
            {
                _errors++;
                ModLog.Error($"[Encounters] Could not list the people in {settlement.StringId}", (ex as TargetInvocationException)?.InnerException ?? ex);
            }
        }

        /// <summary>The heroes the player can find in the settlement's locations.</summary>
        public static IEnumerable<Hero> People(Settlement settlement) =>
            settlement.LocationComplex.GetListOfCharacters().Select(c => c.Character?.HeroObject).Where(h => h != null).Distinct();

        /// <summary>As the overlay's quick talk.</summary>
        public static void Open(Hero hero)
        {
            if (hero == null || Campaign.Current.ConversationManager.IsConversationInProgress) return;
            CampaignMapConversation.OpenConversation(
                new ConversationCharacterData(CharacterObject.PlayerCharacter, isCivilianEquipmentRequiredForLeader: true),
                new ConversationCharacterData(hero.CharacterObject, isCivilianEquipmentRequiredForLeader: true));
        }
    }
}

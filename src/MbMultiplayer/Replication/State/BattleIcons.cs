using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.MapEvents;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Client side: the crossed swords (and sound) of battles, raids and sieges on the campaign map.
    /// The game makes them in MapEvent.Initialize and OnAfterLoad and removes them in FinalizeEvent. A
    /// client gets battles as plain state and runs none of these, so after every state batch the icons
    /// are brought in line with the battles that are going on.
    /// </summary>
    [UsesGameApi]
    internal static class BattleIcons
    {
        private static readonly PropertyInfo VisibleProperty = GameApi.Property(typeof(MapEvent), "IsVisible");

        private static readonly HashSet<MapEvent> Shown = new HashSet<MapEvent>();
        private static Campaign _campaign;
        private static int _errors;

        public static int Added { get; private set; }
        public static int Removed { get; private set; }

        /// <summary>Battles going on without an icon, and icons of battles that are over. Both should be 0.</summary>
        public static int Wrong => Campaign.Current.MapEventManager.MapEvents.Count(e => !e.IsFinalized && e.MapEventVisual == null) +
                                   Shown.Count(e => e.IsFinalized || !Campaign.Current.MapEventManager.MapEvents.Contains(e));

        public static void Update()
        {
            Campaign campaign = Campaign.Current;
            if (campaign?.MapEventManager == null || campaign.VisualCreator?.MapEventVisualCreator == null) return;
            if (_campaign != campaign)
            {
                _campaign = campaign;
                Shown.Clear();
                Added = Removed = 0;
            }

            var current = new HashSet<MapEvent>(campaign.MapEventManager.MapEvents.Where(e => e != null && !e.IsFinalized));
            foreach (MapEvent battle in Shown.Where(e => !current.Contains(e)).ToList())
            {
                Shown.Remove(battle);
                Removed++;
                Try(() => battle.MapEventVisual?.OnMapEventEnd(), "remove");
                battle.MapEventVisual = null;
            }
            foreach (MapEvent battle in current)
            {
                // The game updates this when a party's own visibility changes, not when a visible party arrives as state.
                bool visible = battle.InvolvedParties.Any(p => p != null && p.IsVisible);
                if (battle.MapEventVisual == null)
                {
                    Added++;
                    Try(() =>
                    {
                        battle.MapEventVisual = campaign.VisualCreator.CreateMapEventVisual(battle);
                        VisibleProperty.SetValue(battle, visible);
                        battle.MapEventVisual.Initialize(battle.Position, visible);
                    }, "add");
                }
                else if (battle.IsVisible != visible)
                {
                    Try(() => VisibleProperty.SetValue(battle, visible), "show");
                }
                Shown.Add(battle); // those made by the loader too
            }
        }

        private static void Try(Action action, string step)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                if (_errors++ < 10) ModLog.Error($"[State] Battle icon: {step} failed", ex is TargetInvocationException t ? t.InnerException : ex);
            }
        }
    }
}

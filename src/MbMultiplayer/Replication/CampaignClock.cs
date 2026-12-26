using MbMultiplayer.Diagnostics;
using System.Reflection;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Replication
{
    /// <summary>
    /// Raw access to the campaign clock. CampaignTime.NumTicks, CampaignTime.TimeTicksPerSecond,
    /// Campaign.MapTimeTracker and MapTimeTracker._numTicks are all internal/private.
    /// </summary>
    [UsesGameApi]
    internal static class CampaignClock
    {
        private static readonly PropertyInfo TrackerProperty = GameApi.Property(typeof(Campaign), "MapTimeTracker");
        private static readonly FieldInfo NumTicksField = GameApi.Field(TrackerProperty?.PropertyType, "_numTicks");

        private static readonly FieldInfo TicksPerSecondField = GameApi.Field(typeof(CampaignTime), "TimeTicksPerSecond");

        /// <summary>Read on every use: the game computes it when a campaign starts (0 before that).</summary>
        public static long TicksPerSecond => (long)TicksPerSecondField.GetValue(null);

        public static long Ticks
        {
            get => (long)NumTicksField.GetValue(TrackerProperty.GetValue(Campaign.Current));
            set => NumTicksField.SetValue(TrackerProperty.GetValue(Campaign.Current), value);
        }
    }
}

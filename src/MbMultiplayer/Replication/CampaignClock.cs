using System.Reflection;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Replication
{
    /// <summary>
    /// Raw access to the campaign clock. CampaignTime.NumTicks, CampaignTime.TimeTicksPerSecond,
    /// Campaign.MapTimeTracker and MapTimeTracker._numTicks are all internal/private.
    /// </summary>
    internal static class CampaignClock
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly PropertyInfo TrackerProperty = typeof(Campaign).GetProperty("MapTimeTracker", Any);
        private static FieldInfo _numTicksField;

        public static readonly long TicksPerSecond =
            (long)typeof(CampaignTime).GetField("TimeTicksPerSecond", Any).GetValue(null);

        public static long Ticks
        {
            get => (long)NumTicksField().GetValue(TrackerProperty.GetValue(Campaign.Current));
            set => NumTicksField().SetValue(TrackerProperty.GetValue(Campaign.Current), value);
        }

        private static FieldInfo NumTicksField()
        {
            if (_numTicksField == null)
            {
                object tracker = TrackerProperty.GetValue(Campaign.Current);
                _numTicksField = tracker.GetType().GetField("_numTicks", Any);
            }
            return _numTicksField;
        }
    }
}

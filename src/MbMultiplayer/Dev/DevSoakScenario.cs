using MbMultiplayer.Replication.State;
using MbMultiplayer.Session;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// MBMP_CLIENT_SOAK=seconds (client): only watches the host's world for that long, then checks that
    /// it kept arriving and was applied without errors. Run it with MBMP_HOST_TIME=fast.
    /// </summary>
    internal static class DevSoakScenario
    {
        private static readonly float Seconds =
            float.TryParse(Environment.GetEnvironmentVariable("MBMP_CLIENT_SOAK"), out float s) ? s : 0f;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Soak");
        private static double _start = -1;
        private static CampaignTime _startTime;
        private static bool _done;

        public static void Tick()
        {
            if (Seconds <= 0 || _done || !CoopSession.IsClientInGame || Campaign.Current == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (_start < 0)
            {
                // The host's clock arrives with the first snapshots.
                if (CoopSession.ClientStateChannel == null) return;
                _start = now;
                return;
            }
            if (_startTime == CampaignTime.Zero && now >= _start + 5) _startTime = CampaignTime.Now;
            if (now < _start + Seconds) return;
            _done = true;
            var state = CoopSession.ClientStateChannel;
            double days = (CampaignTime.Now - _startTime).ToDays;
            Checks.Check("campaign time runs", days > Seconds / 120, $"{days:F1} days in {Seconds:F0} s");
            Checks.Check("battle icons follow the battles", BattleIcons.Wrong == 0 && BattleIcons.Added > 0 && BattleIcons.Removed > 0,
                         $"{BattleIcons.Added} added, {BattleIcons.Removed} removed, {BattleIcons.Wrong} wrong");
            var lists = DerivedLists.Differences();
            Checks.Check("lists of settlements, clans and parties follow the world", lists.Count == 0 && DerivedLists.Changed > 0 && DerivedLists.Errors == 0,
                         $"{DerivedLists.Stats}; {string.Join("; ", lists.Take(5))}");
            Checks.Check("behaviors loaded without errors", state.BehaviorLoads > 0 && state.BehaviorErrors == 0, state.BehaviorStats);
            Checks.Finish();
        }
    }
}

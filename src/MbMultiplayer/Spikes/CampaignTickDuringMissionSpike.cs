using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer.Spikes
{
    /// <summary>
    /// Spike S1b. Question: can the host's game keep simulating the campaign while the host is inside
    /// a mission (town walk, battle)? In single player the campaign is frozen during missions. If this
    /// works, the host's own game can be the authoritative campaign server (the map scene, and thus the
    /// native navigation mesh, stays loaded), and no second game instance is needed.
    ///
    /// Measures: campaign time advance, AI lord party movement, pathfinding availability, per-tick cost, errors.
    /// </summary>
    internal sealed class CampaignTickDuringMissionSpike : MissionLogic
    {
        private const int MaxErrorsBeforeDisable = 20;
        private const double ReportIntervalSeconds = 10;

        private static readonly Action<Campaign, float> RealTick = CreateTickDelegate<Action<Campaign, float>>("RealTick");
        private static readonly Action<Campaign> Tick = CreateTickDelegate<Action<Campaign>>("Tick");

        private readonly Stopwatch _wall = new Stopwatch();
        private readonly Stopwatch _tickCost = new Stopwatch();
        private readonly Dictionary<string, int> _errors = new Dictionary<string, int>();
        private Dictionary<MobileParty, Vec2> _startPositions;
        private CampaignTime _startTime;
        private CampaignTimeControlMode _previousMode;
        private long _ticks;
        private double _lastTotalMs;
        private double _maxTickMs;
        private int _ticksOver16Ms;
        private double _nextReport = ReportIntervalSeconds;
        private bool _disabled;

        public override MissionBehaviorType BehaviorType => MissionBehaviorType.Other;

        private static T CreateTickDelegate<T>(string name) where T : Delegate
        {
            MethodInfo method = typeof(Campaign).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return method == null ? null : (T)Delegate.CreateDelegate(typeof(T), method);
        }

        private bool _initialized;

        public override void OnBehaviorInitialize()
        {
            base.OnBehaviorInitialize();
            Initialize();
        }

        private void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            Campaign campaign = Campaign.Current;
            if (RealTick == null || Tick == null)
            {
                _disabled = true;
                ModLog.Error("[S1b] Campaign.RealTick/Tick not found, spike disabled.");
                return;
            }

            _startTime = CampaignTime.Now;
            _previousMode = campaign.TimeControlMode;
            _startPositions = MobileParty.All
                .Where(p => p.IsActive && p.IsLordParty && p.LeaderHero != null)
                .ToDictionary(p => p, p => p.Position.ToVec2());

            MobileParty main = MobileParty.MainParty;
            ModLog.Info($"[S1b] Mission start. Scene='{Mission.SceneName}', mode={Mission.Mode}, " +
                        $"campaign time={_startTime}, timeMode={_previousMode}, " +
                        $"mainParty settlement={main?.CurrentSettlement?.Name}, mapEvent={main?.MapEvent?.EventType.ToString() ?? "none"}, " +
                        $"lord parties tracked={_startPositions.Count}");
            ProbePathfinding("mission start");
            ModLog.Show("S1b: campaign keeps running during this mission (test build)");
            _wall.Start();
        }

        public override void OnMissionTick(float dt)
        {
            base.OnMissionTick(dt);
            Initialize();
            if (_disabled || dt <= 0f) return;

            Campaign campaign = Campaign.Current;
            if (campaign == null) return;

            _tickCost.Start();
            try
            {
                // Missions/encounters set Stop; force play so the clock advances like on the map.
                campaign.SetTimeControlModeLock(false);
                campaign.TimeControlMode = CampaignTimeControlMode.UnstoppablePlay;
                RealTick(campaign, dt);
                Tick(campaign);
            }
            catch (Exception ex)
            {
                string sig = ex.GetType().Name + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
                _errors.TryGetValue(sig, out int count);
                _errors[sig] = count + 1;
                if (count == 0) ModLog.Error("[S1b] Tick error", ex);
                if (_errors.Values.Sum() >= MaxErrorsBeforeDisable)
                {
                    _disabled = true;
                    ModLog.Show("S1b: too many errors, campaign ticking stopped for this mission");
                }
            }
            finally
            {
                _tickCost.Stop();
                _ticks++;
                double tickMs = _tickCost.Elapsed.TotalMilliseconds - _lastTotalMs;
                _lastTotalMs = _tickCost.Elapsed.TotalMilliseconds;
                if (tickMs > _maxTickMs) _maxTickMs = tickMs;
                if (tickMs > 16) _ticksOver16Ms++;
            }

            if (_wall.Elapsed.TotalSeconds >= _nextReport)
            {
                _nextReport += ReportIntervalSeconds;
                Report("progress");
            }
        }

        protected override void OnEndMission()
        {
            Finish();
            base.OnEndMission();
        }

        public override void OnRemoveBehavior()
        {
            Finish();
            base.OnRemoveBehavior();
        }

        private bool _finished;

        private void Finish()
        {
            if (_finished || _startPositions == null) return;
            _finished = true;
            _wall.Stop();

            if (Campaign.Current != null)
            {
                Campaign.Current.TimeControlMode = CampaignTimeControlMode.Stop;
            }

            Report("mission end");
            ProbePathfinding("mission end");
            foreach (var kv in _errors.OrderByDescending(kv => kv.Value))
            {
                ModLog.Info($"[S1b]   error x{kv.Value}: {kv.Key}");
            }
            ModLog.Show($"S1b done: {(CampaignTime.Now - _startTime).ToHours:F1} campaign hours simulated, {_errors.Values.Sum()} errors. Log: {ModLog.FilePath}");
        }

        private void Report(string label)
        {
            try
            {
                ReportAux(label);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[S1b] Report ({label}) failed", ex);
            }
        }

        private void ReportAux(string label)
        {
            int alive = 0, moved = 0;
            float maxDistance = 0f;
            foreach (var kv in _startPositions)
            {
                if (!kv.Key.IsActive) continue;
                alive++;
                float d = kv.Key.Position.ToVec2().Distance(kv.Value);
                if (d > 0.5f) moved++;
                if (d > maxDistance) maxDistance = d;
            }

            double avgMs = _ticks == 0 ? 0 : _tickCost.Elapsed.TotalMilliseconds / _ticks;
            ModLog.Info($"[S1b] {label}: wall={_wall.Elapsed.TotalSeconds:F0}s, ticks={_ticks}, avg tick cost={avgMs:F2}ms, max={_maxTickMs:F1}ms, ticks over 16ms={_ticksOver16Ms}, " +
                        $"campaign {_startTime} -> {CampaignTime.Now} ({(CampaignTime.Now - _startTime).ToHours:F1}h), " +
                        $"lord parties active={alive}, moved={moved}, max distance={maxDistance:F1}, errors={_errors.Values.Sum()}");
        }

        /// <summary>Checks that the native campaign-map navigation mesh answers path queries.</summary>
        private static void ProbePathfinding(string label)
        {
            try
            {
                Settlement[] towns = Settlement.All.Where(s => s.IsTown).Take(2).ToArray();
                if (towns.Length < 2) return;

                CampaignVec2 from = towns[0].GatePosition;
                CampaignVec2 to = towns[1].GatePosition;
                var path = new NavigationPath();
                bool found = Campaign.Current.MapSceneWrapper.GetPathBetweenAIFaces(
                    from.Face, to.Face, from.ToVec2(), to.ToVec2(), 0.3f, path, Array.Empty<int>(), 1f, 0, 0);
                ModLog.Info($"[S1b] Pathfinding probe ({label}): {towns[0].Name} -> {towns[1].Name}: found={found}, points={path.Size}, " +
                            $"faces valid={from.Face.IsValid()}/{to.Face.IsValid()}");
            }
            catch (Exception ex)
            {
                ModLog.Error($"[S1b] Pathfinding probe ({label}) failed", ex);
            }
        }
    }
}

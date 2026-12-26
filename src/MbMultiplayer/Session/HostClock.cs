using HarmonyLib;
using MbMultiplayer.Diagnostics;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side, while other players are in the game: the world does not wait for the host (R9).
    ///   In a menu the game stops the clock: it is started again.
    ///   In a mission the game does not tick the campaign at all: it is ticked here (D3, D26).
    /// The host still controls time (R10): after pressing pause it stays stopped until they press play.
    /// Only the player's buttons and keys go through Campaign.SetTimeSpeed; the game itself writes
    /// Campaign.TimeControlMode, which is how the two are told apart.
    /// </summary>
    [UsesGameApi]
    [HarmonyPatch(typeof(Campaign), nameof(Campaign.SetTimeSpeed))]
    internal static class HostClock
    {
        private const float LongestTick = 0.1f;
        private const int MaxErrors = 20;

        private static readonly Action<Campaign, float> RealTick =
            GameApi.Delegate<Action<Campaign, float>>(GameApi.Method(typeof(Campaign), "RealTick"));
        private static readonly Action<Campaign> CampaignTick =
            GameApi.Delegate<Action<Campaign>>(GameApi.Method(typeof(Campaign), "Tick"));

        private static bool _paused;

        [HarmonyPostfix]
        private static void AfterSetTimeSpeed(int speed) => _paused = speed == 0;

        private static Mission _mission;
        private static CampaignTimeControlMode _modeBefore;
        private static CampaignTime _missionStart;
        private static readonly Stopwatch Cost = new Stopwatch();
        private static double _longest;
        private static int _ticks, _errors;

        private static bool WorldGoesOn => CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0;

        /// <summary>
        /// The host's party while the host is in a menu or a mission: nobody may start an encounter with it
        /// (in single player nobody could, the world stood still).
        /// </summary>
        public static bool IsHostPartyFrozen(MobileParty party) =>
            party != null && party.IsMainParty && WorldGoesOn &&
            (Mission.Current != null || GameStateManager.Current?.ActiveState is MapState { AtMenu: true });

        public static void Reset() => _paused = false;

        /// <summary>Every frame, before the replicators look at the world.</summary>
        public static void Tick(float dt)
        {
            Campaign campaign = Campaign.Current;
            Mission mission = Mission.Current;
            if (_mission != null && _mission != mission) EndMission(campaign);
            if (campaign == null || !WorldGoesOn || _paused) return;

            if (GameStateManager.Current?.ActiveState is MapState map)
            {
                if (map.AtMenu && !campaign.ConversationManager.IsConversationInProgress && IsStopped(campaign)) Play(campaign);
                return;
            }
            if (mission == null || !(GameStateManager.Current?.ActiveState is MissionState)) return;
            // A mission without a map below it is not part of the campaign (character creation).
            if (!campaign.GameStarted || !GameStateManager.Current.GameStates.Any(s => s is MapState)) return;
            if (_mission == null) BeginMission(campaign, mission);
            if (_errors >= MaxErrors || dt <= 0f) return;

            double before = Cost.Elapsed.TotalMilliseconds;
            Cost.Start();
            try
            {
                Play(campaign);
                RealTick(campaign, Math.Min(dt, LongestTick));
                CampaignTick(campaign);
                _ticks++;
            }
            catch (Exception ex)
            {
                if (_errors++ < 3) ModLog.Error("[Clock] Campaign tick during a mission failed", ex);
                if (_errors == MaxErrors) ModLog.Error("[Clock] Too many errors: the campaign stands still until the mission ends");
            }
            finally
            {
                Cost.Stop();
                _longest = Math.Max(_longest, Cost.Elapsed.TotalMilliseconds - before);
            }
        }

        private static bool IsStopped(Campaign campaign) =>
            campaign.TimeControlMode == CampaignTimeControlMode.Stop || campaign.TimeControlMode == CampaignTimeControlMode.FastForwardStop;

        private static void Play(Campaign campaign)
        {
            if (campaign.TimeControlMode == CampaignTimeControlMode.UnstoppablePlay) return;
            campaign.SetTimeControlModeLock(false);
            campaign.TimeControlMode = CampaignTimeControlMode.UnstoppablePlay;
        }

        private static void BeginMission(Campaign campaign, Mission mission)
        {
            _mission = mission;
            _modeBefore = campaign.TimeControlMode;
            _missionStart = CampaignTime.Now;
            _ticks = _errors = 0;
            _longest = 0;
            Cost.Reset();
            ModLog.Info($"[Clock] The host is in mission '{mission.SceneName}'; the campaign goes on");
        }

        private static void EndMission(Campaign campaign)
        {
            _mission = null;
            if (campaign == null) return;
            campaign.TimeControlMode = _modeBefore; // what the game expects to find; a menu starts it again
            ModLog.Info($"[Clock] Mission over: {(CampaignTime.Now - _missionStart).ToHours:F1} campaign hours in {_ticks} ticks, " +
                        $"{(_ticks > 0 ? Cost.Elapsed.TotalMilliseconds / _ticks : 0):F2} ms each, longest {_longest:F1} ms, {_errors} errors");
        }
    }
}

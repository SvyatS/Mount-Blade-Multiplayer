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
    ///   In a mission, and under a conversation on the map, the game does not tick the campaign at all:
    ///   it is ticked here (D3, D26, D32).
    /// In full screens (inventory, party, clan...) it does stand still: they work on the world itself.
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

        /// <summary>What keeps the game from ticking the campaign: a mission or the conversation manager.</summary>
        private static object _busyWith;
        private static CampaignTimeControlMode _modeBefore;
        private static CampaignTime _busyStart;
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
            (Mission.Current != null || GameStateManager.Current?.ActiveState is MapState map && (map.AtMenu || IsTalking));

        private static bool IsTalking => Campaign.Current?.ConversationManager?.IsConversationInProgress == true;

        public static void Reset()
        {
            _paused = false;
            HostEncounter.Release();
        }

        /// <summary>Every frame, before the replicators look at the world.</summary>
        public static void Tick(float dt)
        {
            Campaign campaign = Campaign.Current;
            object busyWith = campaign == null ? null : NotTicking(campaign);
            if (_busyWith != null && _busyWith != busyWith) EndBusy(campaign);
            HostEncounter.Tick(WorldGoesOn);
            if (campaign == null || !WorldGoesOn || _paused) return;

            if (busyWith == null)
            {
                if (GameStateManager.Current?.ActiveState is MapState { AtMenu: true } && !IsTalking && IsStopped(campaign)) Play(campaign);
                return;
            }
            if (_busyWith == null) BeginBusy(campaign, busyWith);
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
                if (_errors++ < 3) ModLog.Error("[Clock] Campaign tick during a mission or conversation failed", ex);
                if (_errors == MaxErrors) ModLog.Error("[Clock] Too many errors: the campaign stands still until it is over");
            }
            finally
            {
                Cost.Stop();
                _longest = Math.Max(_longest, Cost.Elapsed.TotalMilliseconds - before);
            }
        }

        private static object NotTicking(Campaign campaign)
        {
            GameStateManager states = GameStateManager.Current;
            if (states?.ActiveState is MapState) return IsTalking && states.ActiveStateDisabledByUser ? campaign.ConversationManager : null;
            // A mission without a map below it is not part of the campaign (character creation).
            return states?.ActiveState is MissionState && campaign.GameStarted && states.GameStates.Any(s => s is MapState) ? Mission.Current : null;
        }

        private static bool IsStopped(Campaign campaign) =>
            campaign.TimeControlMode == CampaignTimeControlMode.Stop || campaign.TimeControlMode == CampaignTimeControlMode.FastForwardStop;

        private static void Play(Campaign campaign)
        {
            if (campaign.TimeControlMode == CampaignTimeControlMode.UnstoppablePlay) return;
            campaign.SetTimeControlModeLock(false);
            campaign.TimeControlMode = CampaignTimeControlMode.UnstoppablePlay;
        }

        private static void BeginBusy(Campaign campaign, object busyWith)
        {
            _busyWith = busyWith;
            _modeBefore = campaign.TimeControlMode;
            _busyStart = CampaignTime.Now;
            _ticks = _errors = 0;
            _longest = 0;
            Cost.Reset();
            ModLog.Info($"[Clock] The host is in {(busyWith is Mission mission ? $"mission '{mission.SceneName}'" : "a conversation")}; the campaign goes on");
        }

        private static void EndBusy(Campaign campaign)
        {
            string what = _busyWith is Mission ? "Mission" : "Conversation";
            _busyWith = null;
            if (campaign == null) return;
            campaign.TimeControlMode = _modeBefore; // what the game expects to find; a menu starts it again
            ModLog.Info($"[Clock] {what} over: {(CampaignTime.Now - _busyStart).ToHours:F1} campaign hours in {_ticks} ticks, " +
                        $"{(_ticks > 0 ? Cost.Elapsed.TotalMilliseconds / _ticks : 0):F2} ms each, longest {_longest:F1} ms, {_errors} errors");
        }
    }
}

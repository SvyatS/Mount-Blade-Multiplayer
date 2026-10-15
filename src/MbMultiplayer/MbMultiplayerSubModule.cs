using MbMultiplayer.Spikes;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer
{
    public class MbMultiplayerSubModule : MBSubModuleBase
    {
        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();
            ModLog.Info($"MbMultiplayer v0.0.1 loaded. Log file: {ModLog.FilePath}");
        }

        protected override void OnBeforeInitialModuleScreenSetAsRoot()
        {
            base.OnBeforeInitialModuleScreenSetAsRoot();
            ModLog.Show("MbMultiplayer v0.0.1 loaded");
            if (!LoopbackNetworkSpike.IsEnabled)
            {
                LoopbackNetworkSpike.TryStart();
            }
        }

        // MBMP_QUIT_AFTER=seconds: graceful exit for automated test runs. Killing the process makes
        // the next launch stop at the "Safe Mode" prompt.
        private static readonly float QuitAfterSeconds =
            float.TryParse(System.Environment.GetEnvironmentVariable("MBMP_QUIT_AFTER"), out float s) ? s : -1f;
        private float _runSeconds;
        private bool _quitRequested;

        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
            _runSeconds += dt;
            if (QuitAfterSeconds > 0 && !_quitRequested && _runSeconds >= QuitAfterSeconds)
            {
                _quitRequested = true;
                ModLog.Info($"MBMP_QUIT_AFTER reached ({QuitAfterSeconds}s), quitting");
                TaleWorlds.Engine.Utilities.QuitGame();
            }
            DevAutomation.Tick();
            LoopbackNetworkSpike.Tick();
            NativeNetworkSpike.Tick(dt);
        }

        protected override void OnSubModuleUnloaded()
        {
            LoopbackNetworkSpike.Stop();
            NativeNetworkSpike.Stop();
            base.OnSubModuleUnloaded();
        }

        protected override void OnGameStart(Game game, IGameStarter gameStarterObject)
        {
            base.OnGameStart(game, gameStarterObject);
            ModLog.Info($"Game start: {game.GameType?.GetType().FullName}");
        }

        // Must be the "Before" hook: Mission.AfterStart calls OnBehaviorInitialize on the behaviors
        // between OnBeforeMissionBehaviorInitialize and OnMissionBehaviorInitialize, so behaviors added
        // in the latter never get OnBehaviorInitialize.
        public override void OnBeforeMissionBehaviorInitialize(Mission mission)
        {
            base.OnBeforeMissionBehaviorInitialize(mission);

            // Spike S1b: only inside a campaign (not custom battle / multiplayer).
            if (Campaign.Current != null)
            {
                mission.AddMissionBehavior(new CampaignTickDuringMissionSpike());
            }
        }
    }
}

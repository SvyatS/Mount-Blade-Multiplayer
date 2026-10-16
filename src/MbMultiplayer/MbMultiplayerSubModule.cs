using MbMultiplayer.Session;
using MbMultiplayer.Spikes;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer
{
    public class MbMultiplayerSubModule : MBSubModuleBase
    {
        private static readonly bool S1bSpikeEnabled = System.Environment.GetEnvironmentVariable("MBMP_S1B") == "1";

        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();
            ModLog.Info($"MbMultiplayer {LocalPlayer.ModVersion} loaded on thread {System.Threading.Thread.CurrentThread.ManagedThreadId}. Log file: {ModLog.FilePath}");
            Diagnostics.Watchdog.Start();
            try
            {
                var harmony = new HarmonyLib.Harmony("mbmultiplayer");
                harmony.PatchAll(typeof(MbMultiplayerSubModule).Assembly);
                Patches.SinglePlayerGuards.Apply(harmony);
                Patches.ClientWorldPatches.Apply(harmony);
            }
            catch (System.Exception ex)
            {
                ModLog.Error("Harmony patching failed", ex);
            }
            CoopSession.AddMainMenuOptions();
        }

        public override void OnGameEnd(Game game)
        {
            CoopSession.OnGameEnded();
            base.OnGameEnd(game);
        }

        protected override void OnBeforeInitialModuleScreenSetAsRoot()
        {
            base.OnBeforeInitialModuleScreenSetAsRoot();
            ModLog.Show($"MbMultiplayer {LocalPlayer.ModVersion} loaded");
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
            Diagnostics.Watchdog.Beat();
            PlayerContext.CaptureMainThread();
            Diagnostics.Watchdog.Step = "game frame (outside the mod)";
            _runSeconds += dt;
            if (QuitAfterSeconds > 0 && !_quitRequested && _runSeconds >= QuitAfterSeconds)
            {
                _quitRequested = true;
                ModLog.Info($"MBMP_QUIT_AFTER reached ({QuitAfterSeconds}s), quitting");
                TaleWorlds.Engine.Utilities.QuitGame();
            }
            DevAutomation.Tick();
            CoopSession.Tick(dt);
            LoopbackNetworkSpike.Tick();
            NativeNetworkSpike.Tick(dt);
            Diagnostics.Watchdog.Step = "game frame (outside the mod)";
        }

        protected override void OnSubModuleUnloaded()
        {
            CoopSession.Shutdown();
            LoopbackNetworkSpike.Stop();
            NativeNetworkSpike.Stop();
            base.OnSubModuleUnloaded();
        }

        protected override void OnGameStart(Game game, IGameStarter gameStarterObject)
        {
            base.OnGameStart(game, gameStarterObject);
            ModLog.Info($"Game start: {game.GameType?.GetType().FullName}");
            if (gameStarterObject is CampaignGameStarter campaignStarter)
            {
                campaignStarter.AddBehavior(new CoopPlayersBehavior());
            }
        }

        // Must be the "Before" hook: Mission.AfterStart calls OnBehaviorInitialize on the behaviors
        // between OnBeforeMissionBehaviorInitialize and OnMissionBehaviorInitialize, so behaviors added
        // in the latter never get OnBehaviorInitialize.
        public override void OnBeforeMissionBehaviorInitialize(Mission mission)
        {
            base.OnBeforeMissionBehaviorInitialize(mission);

            // Spike S1b (MBMP_S1B=1): only inside a campaign (not custom battle / multiplayer).
            if (S1bSpikeEnabled && Campaign.Current != null)
            {
                mission.AddMissionBehavior(new CampaignTickDuringMissionSpike());
            }
        }
    }
}

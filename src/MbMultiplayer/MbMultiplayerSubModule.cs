using MbMultiplayer.Diagnostics;
using MbMultiplayer.Session;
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
            ModLog.Info($"MbMultiplayer {LocalPlayer.ModVersion} loaded on thread {System.Threading.Thread.CurrentThread.ManagedThreadId}. Log file: {ModLog.FilePath}");
            Watchdog.Start();
            ExceptionTrace.Start();
            try
            {
                GameTargets.Verify();
                var harmony = new HarmonyLib.Harmony("mbmultiplayer");
                GameTargets.Patch(harmony);
                Patches.SinglePlayerGuards.Apply(harmony);
                Patches.ClientWorldPatches.Apply(harmony);
            }
            catch (System.Exception ex)
            {
                GameApi.Record("start-up", "patching", false);
                ModLog.Error("Harmony patching failed", ex);
            }
            GameTargets.Report();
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
            ModLog.Info($"Game {MBSaveLoad.CurrentVersion}, built for {GameTargets.BuiltForGame}; modules: {string.Join(", ", LocalPlayer.Version.Modules)}");
            GameTargets.ShowProblems(MBSaveLoad.CurrentVersion.ToString());
#if DEBUG
            Dev.DevAutomation.OnMainMenu();
#endif
        }

        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
            Watchdog.Beat();
            PlayerContext.CaptureMainThread();
            Watchdog.Step = "game frame (outside the mod)";
#if DEBUG
            Dev.DevAutomation.Tick(dt);
#endif
            CoopSession.Tick(dt);
            Watchdog.Step = "game frame (outside the mod)";
        }

        protected override void OnSubModuleUnloaded()
        {
            CoopSession.Shutdown();
#if DEBUG
            Dev.DevAutomation.OnUnload();
#endif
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
    }
}

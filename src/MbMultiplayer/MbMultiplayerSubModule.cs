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

using SandBox;
using System;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer
{
    /// <summary>
    /// Helpers for unattended test runs, driven by environment variables:
    ///   MBMP_AUTOLOAD=saveName  load that save as soon as the main menu is active.
    /// </summary>
    internal static class DevAutomation
    {
        private static readonly string AutoLoadSave = Environment.GetEnvironmentVariable("MBMP_AUTOLOAD");
        private static bool _autoLoadDone;

        public static void Tick()
        {
            if (AutoLoadSave == null || _autoLoadDone) return;
            if (!(GameStateManager.Current?.ActiveState is InitialState)) return;

            _autoLoadDone = true;
            try
            {
                var save = MBSaveLoad.GetSaveFiles().FirstOrDefault(s => s.Name.Equals(AutoLoadSave, StringComparison.OrdinalIgnoreCase));
                if (save == null)
                {
                    ModLog.Error($"[Dev] Autoload: save '{AutoLoadSave}' not found");
                    return;
                }

                // Bypass SandBoxSaveHelper.TryLoadSave: its compatibility prompts would block an unattended run.
                ModLog.Info($"[Dev] Autoload: loading '{save.Name}'");
                MBGameManager.StartNewGame(new SandBoxGameManager(MBSaveLoad.LoadSaveGameData(save.Name)));
            }
            catch (Exception ex)
            {
                ModLog.Error("[Dev] Autoload failed", ex);
            }
        }
    }
}

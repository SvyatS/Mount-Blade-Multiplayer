using MbMultiplayer.Session;
using SandBox;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer
{
    /// <summary>
    /// Helpers for unattended test runs, driven by environment variables:
    ///   MBMP_AUTOLOAD=saveName  load that save as soon as the main menu is active (single player).
    ///   MBMP_HOST=saveName      host a co-op session from that save.
    ///   MBMP_JOIN=ip[:port]     join a co-op session; retries while the host is still starting.
    /// </summary>
    internal static class DevAutomation
    {
        private static readonly string AutoLoadSave = Environment.GetEnvironmentVariable("MBMP_AUTOLOAD");
        private static readonly string HostSave = Environment.GetEnvironmentVariable("MBMP_HOST");
        private static readonly string JoinAddress = Environment.GetEnvironmentVariable("MBMP_JOIN");

        private const int MaxJoinAttempts = 12;
        private static readonly TimeSpan JoinRetryDelay = TimeSpan.FromSeconds(5);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static bool _done;
        private static int _joinAttempts;
        private static TimeSpan _nextJoin = TimeSpan.Zero;

        public static void Tick()
        {
            if (_done || !(GameStateManager.Current?.ActiveState is InitialState)) return;

            try
            {
                if (AutoLoadSave != null)
                {
                    _done = true;
                    var save = FindSave(AutoLoadSave);
                    if (save == null) return;
                    // Bypass SandBoxSaveHelper.TryLoadSave: its compatibility prompts would block an unattended run.
                    ModLog.Info($"[Dev] Autoload: loading '{save.Name}'");
                    MBGameManager.StartNewGame(new SandBoxGameManager(MBSaveLoad.LoadSaveGameData(save.Name)));
                }
                else if (HostSave != null)
                {
                    _done = true;
                    var save = FindSave(HostSave);
                    if (save != null) CoopSession.HostFromSave(save, skipCompatibilityPrompts: true);
                }
                else if (JoinAddress != null && CoopSession.Role == CoopRole.None && Clock.Elapsed >= _nextJoin)
                {
                    if (++_joinAttempts > MaxJoinAttempts)
                    {
                        _done = true;
                        ModLog.Error("[Dev] Join: giving up");
                        return;
                    }
                    if (!CoopSession.TryParseAddress(JoinAddress, out string host, out int port))
                    {
                        _done = true;
                        ModLog.Error($"[Dev] Join: bad address '{JoinAddress}'");
                        return;
                    }
                    ModLog.Info($"[Dev] Join attempt {_joinAttempts} to {host}:{port}");
                    _nextJoin = Clock.Elapsed + JoinRetryDelay;
                    CoopSession.Join(host, port);
                }
            }
            catch (Exception ex)
            {
                _done = true;
                ModLog.Error("[Dev] Automation failed", ex);
            }
        }

        private static TaleWorlds.SaveSystem.SaveGameFileInfo FindSave(string name)
        {
            var save = MBSaveLoad.GetSaveFiles().FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (save == null) ModLog.Error($"[Dev] Save '{name}' not found");
            return save;
        }
    }
}

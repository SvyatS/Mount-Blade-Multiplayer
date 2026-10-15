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

        private static readonly string SaveAsAfterJoin = Environment.GetEnvironmentVariable("MBMP_SAVE_AS");
        private static readonly bool TrySaveAsClient = Environment.GetEnvironmentVariable("MBMP_TRY_SAVE") == "1";
        private static bool _inGameActionsDone;

        public static void Tick()
        {
            TickInGame();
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

        /// <summary>
        ///   MBMP_SAVE_AS=name  host: save the campaign under that name once a player is in the game.
        ///   MBMP_TRY_SAVE=1    client: attempt a quick save once in the game (must be blocked).
        /// </summary>
        /// <summary>MBMP_HOST_TIME=play|fast: keep the host's clock running (menus would otherwise stop it).</summary>
        private static readonly string HostTime = Environment.GetEnvironmentVariable("MBMP_HOST_TIME");

        private static void ForceHostTime()
        {
            var campaign = TaleWorlds.CampaignSystem.Campaign.Current;
            if (HostTime == null || campaign == null || CoopSession.Role != CoopRole.Host || CoopSession.PlayersInGame == 0) return;
            campaign.SetTimeControlModeLock(false);
            campaign.TimeControlMode = HostTime == "fast"
                ? TaleWorlds.CampaignSystem.CampaignTimeControlMode.UnstoppableFastForward
                : TaleWorlds.CampaignSystem.CampaignTimeControlMode.UnstoppablePlay;
        }

        private static void TickInGame()
        {
            ForceHostTime();
            if (_inGameActionsDone || TaleWorlds.CampaignSystem.Campaign.Current == null) return;
            try
            {
                if (SaveAsAfterJoin != null && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0)
                {
                    _inGameActionsDone = true;
                    ModLog.Info($"[Dev] Saving the session as '{SaveAsAfterJoin}'");
                    TaleWorlds.CampaignSystem.Campaign.Current.SaveHandler.SaveAs(SaveAsAfterJoin);
                }
                else if (TrySaveAsClient && CoopSession.IsClientInGame)
                {
                    _inGameActionsDone = true;
                    ModLog.Info("[Dev] Client tries to quick save");
                    TaleWorlds.CampaignSystem.Campaign.Current.SaveHandler.QuickSaveCurrentGame();
                }
            }
            catch (Exception ex)
            {
                _inGameActionsDone = true;
                ModLog.Error("[Dev] In-game automation failed", ex);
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

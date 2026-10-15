using MbMultiplayer.Core.Session;
using System;
using System.IO;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.ModuleManager;

namespace MbMultiplayer.Session
{
    /// <summary>Identity and version info of this game instance.</summary>
    internal static class LocalPlayer
    {
        public const string ModVersion = "v0.0.1";

        private static string _playerId;

        /// <summary>
        /// Stable per-machine id until Steam identity arrives (S4). MBMP_PLAYER_ID overrides it, so
        /// two local test instances are different players.
        /// </summary>
        public static string PlayerId
        {
            get
            {
                if (_playerId != null) return _playerId;

                string overrideId = Environment.GetEnvironmentVariable("MBMP_PLAYER_ID");
                if (!string.IsNullOrEmpty(overrideId)) return _playerId = overrideId;

                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Mount and Blade II Bannerlord", "Configs", "MbMultiplayer");
                string file = Path.Combine(dir, "player-id.txt");
                try
                {
                    if (File.Exists(file))
                    {
                        _playerId = File.ReadAllText(file).Trim();
                    }
                    if (string.IsNullOrEmpty(_playerId))
                    {
                        Directory.CreateDirectory(dir);
                        _playerId = Guid.NewGuid().ToString("N");
                        File.WriteAllText(file, _playerId);
                    }
                }
                catch (Exception ex)
                {
                    ModLog.Error("Could not persist player id", ex);
                    _playerId = Guid.NewGuid().ToString("N");
                }
                return _playerId;
            }
        }

        public static string Name => Environment.GetEnvironmentVariable("MBMP_PLAYER_NAME") ?? Environment.UserName;

        public static VersionInfo Version => new VersionInfo
        {
            ModVersion = ModVersion,
            GameVersion = MBSaveLoad.CurrentVersion.ToString(),
            Modules = ModuleHelper.GetActiveModules().Select(m => $"{m.Id} {m.Version}").ToArray(),
        };
    }
}

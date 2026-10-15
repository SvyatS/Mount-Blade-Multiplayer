using System;
using System.IO;
using TaleWorlds.Library;

namespace MbMultiplayer
{
    /// <summary>
    /// Minimal file logger: Documents\Mount and Blade II Bannerlord\Logs\MbMultiplayer\mbmp-yyyyMMdd-HHmmss-pid.log.
    /// </summary>
    internal static class ModLog
    {
        private static readonly object Sync = new object();
        private static string _path;

        public static string FilePath
        {
            get
            {
                if (_path == null)
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "Mount and Blade II Bannerlord", "Logs", "MbMultiplayer");
                    Directory.CreateDirectory(dir);
                    // Process id keeps logs apart when several game instances start in the same second.
                    _path = Path.Combine(dir, $"mbmp-{DateTime.Now:yyyyMMdd-HHmmss}-{System.Diagnostics.Process.GetCurrentProcess().Id}.log");
                }
                return _path;
            }
        }

        public static void Info(string message) => Write("INFO", message);

        public static void Error(string message, Exception ex = null) =>
            Write("ERROR", ex == null ? message : $"{message}: {ex}");

        /// <summary>Logs and also shows the message in the game's message feed.</summary>
        public static void Show(string message)
        {
            Info(message);
            try
            {
                InformationManager.DisplayMessage(new InformationMessage("[MbMP] " + message));
            }
            catch
            {
                // UI not available yet; the file log is enough.
            }
        }

        private static void Write(string level, string message)
        {
            lock (Sync)
            {
                try
                {
                    File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
                }
                catch
                {
                    // Logging must never break the game.
                }
            }
        }
    }
}

using System;

namespace MbMultiplayer.Core
{
    /// <summary>Logging sink, so the core stays independent of the game's logger.</summary>
    public interface ILog
    {
        void Info(string message);

        void Error(string message, Exception ex = null);
    }

    public sealed class NullLog : ILog
    {
        public static readonly NullLog Instance = new NullLog();

        public void Info(string message) { }

        public void Error(string message, Exception ex = null) { }
    }
}

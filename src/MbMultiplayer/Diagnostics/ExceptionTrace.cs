using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace MbMultiplayer.Diagnostics
{
    /// <summary>
    /// Writes every new kind of exception to the log at the moment it is thrown, with the whole stack.
    /// An exception that leaves managed code ends the game inside the engine without a word in any log
    /// (the "native crashes" of D21 were such), so by the time it is a crash it is too late to ask.
    /// Most exceptions are caught by someone and harmless: they are INFO, not ERROR.
    /// </summary>
    internal static class ExceptionTrace
    {
        private const int MaxKinds = 60;
        private static readonly HashSet<string> Seen = new HashSet<string>();
        [ThreadStatic] private static bool _busy;

        public static void Start() => AppDomain.CurrentDomain.FirstChanceException += OnException;

        private static void OnException(object sender, FirstChanceExceptionEventArgs e)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                var stack = new StackTrace(2, false);
                string kind = e.Exception.GetType().FullName;
                for (int i = 0; i < Math.Min(4, stack.FrameCount); i++)
                {
                    System.Reflection.MethodBase method = stack.GetFrame(i).GetMethod();
                    kind += "|" + method?.DeclaringType?.FullName + "." + method?.Name;
                }
                lock (Seen)
                {
                    if (Seen.Count >= MaxKinds || !Seen.Add(kind)) return;
                }
                ModLog.Info($"[Exception] {e.Exception.GetType().Name}: {e.Exception.Message}{Environment.NewLine}{stack.ToString().TrimEnd()}");
            }
            catch
            {
                // Diagnostics must never make things worse.
            }
            finally
            {
                _busy = false;
            }
        }
    }
}

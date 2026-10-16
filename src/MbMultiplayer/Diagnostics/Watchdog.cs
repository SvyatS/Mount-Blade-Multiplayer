using System;
using System.Diagnostics;
using System.Threading;

namespace MbMultiplayer.Diagnostics
{
    /// <summary>
    /// Detects a stalled main thread: the main thread reports progress (<see cref="Beat"/>) and what
    /// it is doing (<see cref="Step"/>); if it stops reporting, a background thread logs the last
    /// step and the main thread's stack (.NET Framework can still suspend a thread for that).
    /// </summary>
    internal static class Watchdog
    {
        private static Thread _mainThread;
        private static long _lastBeatTicks;
        private static volatile string _step = "";
        private static Thread _watcher;
        private static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(5);

        /// <summary>Last thing the main thread started doing (cheap: a field write).</summary>
        public static string Step
        {
            get => _step;
            set => _step = value;
        }

        public static void Start()
        {
            if (_watcher != null) return;
            Interlocked.Exchange(ref _lastBeatTicks, Stopwatch.GetTimestamp());
            _watcher = new Thread(Watch) { IsBackground = true, Name = "MbMP watchdog" };
            _watcher.Start();
        }

        /// <summary>
        /// Called every application tick. The watched thread is the one beating: the game loads
        /// modules (where <see cref="Start"/> runs) on another thread.
        /// </summary>
        public static void Beat()
        {
            if (_mainThread != Thread.CurrentThread) _mainThread = Thread.CurrentThread;
            Interlocked.Exchange(ref _lastBeatTicks, Stopwatch.GetTimestamp());
        }

        private static void Watch()
        {
            bool reported = false;
            while (true)
            {
                Thread.Sleep(1000);
                long last = Interlocked.Read(ref _lastBeatTicks);
                double stalledSeconds = (Stopwatch.GetTimestamp() - last) / (double)Stopwatch.Frequency;
                if (stalledSeconds < StallThreshold.TotalSeconds)
                {
                    if (reported) ModLog.Info("[Watchdog] Main thread is running again");
                    reported = false;
                    continue;
                }
                if (reported) continue;
                reported = true;
                ModLog.Error($"[Watchdog] Main thread stalled for {stalledSeconds:F0}s; last step: {_step}\n{MainThreadStack()}");
            }
        }

#pragma warning disable 618 // Thread.Suspend/Resume and StackTrace(Thread, bool) are obsolete but work on .NET Framework.
        private static string MainThreadStack()
        {
            try
            {
                _mainThread.Suspend();
                try
                {
                    return new StackTrace(_mainThread, true).ToString();
                }
                finally
                {
                    _mainThread.Resume();
                }
            }
            catch (Exception ex)
            {
                return "(stack unavailable: " + ex.GetType().Name + ")";
            }
        }
#pragma warning restore 618
    }
}

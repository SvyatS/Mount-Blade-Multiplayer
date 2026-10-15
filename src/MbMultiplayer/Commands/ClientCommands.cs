using MbMultiplayer.Core.Commands;
using System;
using System.Diagnostics;

namespace MbMultiplayer.Commands
{
    /// <summary>
    /// Client side of player commands (M2.3): orders the local UI gives the main party go to the host
    /// instead of changing the local world (ClientMovePatches). The host applies them, and the result
    /// comes back through replication.
    /// </summary>
    internal static class ClientCommands
    {
        private static readonly CommandThrottle Throttle = new CommandThrottle();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static Action<MoveParty> _send;
        private static int _logged;

        /// <summary>Set by the session while the client is in the game; null otherwise.</summary>
        public static void Attach(Action<MoveParty> send) => _send = send;

        public static bool IsAttached => _send != null;

        public static void Move(MoveParty command)
        {
            if (_send == null) return;
            MoveParty now = Throttle.Offer(command, Clock.Elapsed.TotalSeconds);
            if (now != null) Send(now);
        }

        /// <summary>Every frame: delivers a held-back point order.</summary>
        public static void Tick()
        {
            if (_send == null) return;
            MoveParty pending = Throttle.Poll(Clock.Elapsed.TotalSeconds);
            if (pending != null) Send(pending);
        }

        private static void Send(MoveParty command)
        {
            if (_logged++ < 50) ModLog.Info($"[Commands] -> host: {command}");
            _send(command);
        }
    }
}

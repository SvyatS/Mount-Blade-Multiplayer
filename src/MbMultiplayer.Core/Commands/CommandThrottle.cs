namespace MbMultiplayer.Core.Commands
{
    /// <summary>
    /// Client side: keyboard movement issues a GoToPoint every frame. Point orders are sent at most
    /// every <see cref="MinInterval"/> seconds, always ending with the latest one; any other order is
    /// sent at once and supersedes a pending point.
    /// </summary>
    public sealed class CommandThrottle
    {
        public const double MinInterval = 0.1;

        private MoveParty _pending;
        private double _lastSent = double.NegativeInfinity;

        /// <summary>Returns the command to send now, or null if it was held back.</summary>
        public MoveParty Offer(MoveParty command, double now)
        {
            if (command.Kind == MoveKind.GoToPoint && now - _lastSent < MinInterval)
            {
                _pending = command;
                return null;
            }
            _pending = null;
            _lastSent = now;
            return command;
        }

        /// <summary>Call every frame: the held-back point order once its interval is up.</summary>
        public MoveParty Poll(double now)
        {
            if (_pending == null || now - _lastSent < MinInterval) return null;
            MoveParty command = _pending;
            _pending = null;
            _lastSent = now;
            return command;
        }
    }
}

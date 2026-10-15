using LiteNetLib.Utils;
using System;

namespace MbMultiplayer.Core.Transport
{
    public enum Delivery
    {
        ReliableOrdered,
        ReliableUnordered,
        Sequenced,
        Unreliable,
    }

    /// <summary>
    /// Byte transport between peers. Implementations: LiteNetLib (direct IP), later Steam.
    /// Events fire only from <see cref="Poll"/>, i.e. on the caller's (game main) thread.
    /// </summary>
    public interface ITransport : IDisposable
    {
        event Action<int> PeerConnected;

        event Action<int, string> PeerDisconnected;

        event Action<int, NetDataReader> DataReceived;

        bool IsRunning { get; }

        /// <summary>Actual bound port (useful when started on port 0).</summary>
        int LocalPort { get; }

        bool StartServer(int port);

        void StartClient(string host, int port);

        void Send(int peerId, NetDataWriter data, Delivery delivery);

        void Disconnect(int peerId);

        /// <summary>Round-trip time to the peer in milliseconds, or -1 if unknown.</summary>
        int GetRoundTripMs(int peerId);

        void Poll();

        void Stop();
    }
}

using LiteNetLib;
using LiteNetLib.Utils;
using System;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Transport
{
    /// <summary>
    /// LiteNetLib over UDP. Its own thread keeps connections alive while the game's main thread is
    /// blocked (loading a campaign, saving), so long loads do not time out the connection.
    /// </summary>
    public sealed class LiteNetTransport : ITransport
    {
        private readonly string _connectionKey;
        private readonly NetManager _net;
        private readonly Dictionary<int, NetPeer> _peers = new Dictionary<int, NetPeer>();

        public event Action<int> PeerConnected;
        public event Action<int, string> PeerDisconnected;
        public event Action<int, NetDataReader> DataReceived;

        public LiteNetTransport(string connectionKey, int disconnectTimeoutMs = 30000)
        {
            _connectionKey = connectionKey;
            var listener = new EventBasedNetListener();
            listener.ConnectionRequestEvent += request => request.AcceptIfKey(_connectionKey);
            listener.PeerConnectedEvent += peer =>
            {
                _peers[peer.Id] = peer;
                PeerConnected?.Invoke(peer.Id);
            };
            listener.PeerDisconnectedEvent += (peer, info) =>
            {
                _peers.Remove(peer.Id);
                PeerDisconnected?.Invoke(peer.Id, info.Reason.ToString());
            };
            listener.NetworkReceiveEvent += (peer, reader, channel, method) => DataReceived?.Invoke(peer.Id, reader);

            _net = new NetManager(listener)
            {
                AutoRecycle = true,
                // Default 15 ms adds up to ~2 update intervals of latency per round trip.
                UpdateTime = 5,
                DisconnectTimeout = disconnectTimeoutMs,
            };
        }

        public bool IsRunning => _net.IsRunning;

        public int LocalPort => _net.LocalPort;

        public bool StartServer(int port) => _net.Start(port);

        public void StartClient(string host, int port)
        {
            if (!_net.IsRunning)
            {
                _net.Start();
            }
            _net.Connect(host, port, _connectionKey);
        }

        public void Send(int peerId, NetDataWriter data, Delivery delivery)
        {
            if (_peers.TryGetValue(peerId, out NetPeer peer))
            {
                peer.Send(data, ToMethod(delivery));
            }
        }

        public void Disconnect(int peerId)
        {
            if (_peers.TryGetValue(peerId, out NetPeer peer))
            {
                peer.Disconnect();
            }
        }

        public int GetRoundTripMs(int peerId) =>
            _peers.TryGetValue(peerId, out NetPeer peer) ? peer.Ping * 2 : -1;

        public void Poll() => _net.PollEvents();

        public void Stop()
        {
            _net.Stop();
            _peers.Clear();
        }

        public void Dispose() => Stop();

        private static DeliveryMethod ToMethod(Delivery delivery)
        {
            switch (delivery)
            {
                case Delivery.ReliableUnordered: return DeliveryMethod.ReliableUnordered;
                case Delivery.Sequenced: return DeliveryMethod.Sequenced;
                case Delivery.Unreliable: return DeliveryMethod.Unreliable;
                default: return DeliveryMethod.ReliableOrdered;
            }
        }
    }
}

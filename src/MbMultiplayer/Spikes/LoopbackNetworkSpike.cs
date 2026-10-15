using LiteNetLib;
using LiteNetLib.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace MbMultiplayer.Spikes
{
    /// <summary>
    /// Spike S2. Two game instances on one PC talk over LiteNetLib (127.0.0.1).
    /// Enabled by the environment variable MBMP_S2=server|client, so a normal game launch is unaffected.
    ///
    /// Client measures: connect time, RTT of 200 pings (10 Hz), and a 4 MB reliable transfer
    /// (about the size of a campaign save that the host sends to a joining player).
    /// </summary>
    internal static class LoopbackNetworkSpike
    {
        private const int Port = 7777;
        private const string ConnectionKey = "mbmp-s2";
        private const int PingCount = 200;
        private const double PingIntervalMs = 100;
        private const int BlobSize = 4 * 1024 * 1024;

        private const byte MsgPing = 1;
        private const byte MsgPong = 2;
        private const byte MsgBlob = 3;
        private const byte MsgBlobAck = 4;

        private static NetManager _net;
        private static EventBasedNetListener _listener;
        private static string _role;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        // Client state
        private static NetPeer _server;
        private static double _connectStartedMs;
        private static int _pingsSent;
        private static double _nextPingMs;
        private static readonly List<double> Rtts = new List<double>();
        private static double _blobSentMs = -1;
        private static bool _done;

        public static bool IsEnabled => _role != null;

        public static void TryStart()
        {
            string role = Environment.GetEnvironmentVariable("MBMP_S2");
            if (role != "server" && role != "client") return;
            _role = role;

            _listener = new EventBasedNetListener();
            // MBMP_S2_UNSYNCED=1: handle network events on LiteNetLib's thread instead of once per game
            // frame, to separate transport latency from frame-time latency.
            bool unsynced = Environment.GetEnvironmentVariable("MBMP_S2_UNSYNCED") == "1";
            _net = new NetManager(_listener) { AutoRecycle = true, UnconnectedMessagesEnabled = false, UnsyncedEvents = unsynced };
            ModLog.Info($"[S2] role={role}, unsynced events={unsynced}");
            _listener.NetworkReceiveEvent += OnReceive;
            _listener.PeerDisconnectedEvent += (peer, info) => ModLog.Info($"[S2] Peer {peer.Address}:{peer.Port} disconnected: {info.Reason}");

            if (_role == "server")
            {
                _listener.ConnectionRequestEvent += request => request.AcceptIfKey(ConnectionKey);
                _listener.PeerConnectedEvent += peer => ModLog.Info($"[S2] Client connected from {peer.Address}:{peer.Port}");
                bool started = _net.Start(Port);
                ModLog.Show($"S2 server: listening on {Port}: {started}");
            }
            else
            {
                _listener.PeerConnectedEvent += peer =>
                {
                    _server = peer;
                    ModLog.Info($"[S2] Connected to server in {Clock.Elapsed.TotalMilliseconds - _connectStartedMs:F0} ms");
                    _nextPingMs = Clock.Elapsed.TotalMilliseconds;
                };
                _net.Start();
                _connectStartedMs = Clock.Elapsed.TotalMilliseconds;
                _net.Connect("127.0.0.1", Port, ConnectionKey);
                ModLog.Show("S2 client: connecting to 127.0.0.1:" + Port);
            }
        }

        public static void Tick()
        {
            if (_net == null) return;
            _net.PollEvents();

            if (_role != "client" || _server == null || _done) return;

            double now = Clock.Elapsed.TotalMilliseconds;
            if (_pingsSent < PingCount && now >= _nextPingMs)
            {
                var w = new NetDataWriter();
                w.Put(MsgPing);
                w.Put(now);
                _server.Send(w, DeliveryMethod.ReliableOrdered);
                _pingsSent++;
                _nextPingMs += PingIntervalMs;
            }
            else if (_pingsSent >= PingCount && Rtts.Count >= PingCount && _blobSentMs < 0)
            {
                var w = new NetDataWriter();
                w.Put(MsgBlob);
                var blob = new byte[BlobSize];
                new Random(42).NextBytes(blob);
                // PutBytesWithLength stores a ushort length; large payloads need an explicit int length.
                w.Put(blob.Length);
                w.Put(blob);
                _blobSentMs = now;
                _server.Send(w, DeliveryMethod.ReliableOrdered);
                ModLog.Info($"[S2] Sent {BlobSize / 1024} KB blob");
            }
        }

        private static void OnReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
        {
            byte type = reader.GetByte();
            double now = Clock.Elapsed.TotalMilliseconds;
            switch (type)
            {
                case MsgPing:
                {
                    var w = new NetDataWriter();
                    w.Put(MsgPong);
                    w.Put(reader.GetDouble());
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    break;
                }
                case MsgPong:
                    Rtts.Add(now - reader.GetDouble());
                    if (Rtts.Count == PingCount)
                    {
                        var sorted = Rtts.OrderBy(x => x).ToList();
                        ModLog.Info($"[S2] RTT over {PingCount} pings: min={sorted.First():F2} ms, median={sorted[sorted.Count / 2]:F2} ms, " +
                                    $"p95={sorted[(int)(sorted.Count * 0.95)]:F2} ms, max={sorted.Last():F2} ms");
                    }
                    break;
                case MsgBlob:
                {
                    var blob = new byte[reader.GetInt()];
                    reader.GetBytes(blob, blob.Length);
                    var expected = new byte[BlobSize];
                    new Random(42).NextBytes(expected);
                    bool intact = blob.Length == BlobSize && blob.SequenceEqual(expected);
                    ModLog.Info($"[S2] Server received blob: {blob.Length} bytes, intact={intact}");
                    var w = new NetDataWriter();
                    w.Put(MsgBlobAck);
                    w.Put(intact);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    break;
                }
                case MsgBlobAck:
                {
                    bool intact = reader.GetBool();
                    double ms = now - _blobSentMs;
                    ModLog.Info($"[S2] Blob round trip: {ms:F0} ms ({BlobSize / 1024.0 / 1024.0 / (ms / 1000.0):F1} MB/s), intact={intact}");
                    _done = true;
                    ModLog.Show("S2 COMPLETE");
                    break;
                }
            }
        }

        public static void Stop()
        {
            _net?.Stop();
            _net = null;
        }
    }
}

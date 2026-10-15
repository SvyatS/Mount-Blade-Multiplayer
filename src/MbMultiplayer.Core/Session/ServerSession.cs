using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Transport;
using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;

namespace MbMultiplayer.Core.Session
{
    public enum RemotePlayerState
    {
        Handshaking,
        AwaitingWorld,
        Loading,
        InGame,
    }

    public sealed class RemotePlayer
    {
        public int PeerId { get; internal set; }
        public string PlayerId { get; internal set; } = "";
        public string Name { get; internal set; } = "";

        /// <summary>1..MaxRemotePlayers; the host is slot 0.</summary>
        public int Slot { get; internal set; }

        public RemotePlayerState State { get; internal set; }
    }

    /// <summary>
    /// Supplies the world snapshot (a serialized campaign save). Capturing may take several frames,
    /// so the result is delivered through the callback; null bytes mean the capture failed.
    /// </summary>
    public interface IWorldSource
    {
        void CaptureWorld(Action<byte[], string> onCaptured);
    }

    /// <summary>
    /// Host side of a session: handshake, version checks, slot allocation and world transfer.
    /// Not thread-safe; drive it from one thread via <see cref="Poll"/>.
    /// </summary>
    public sealed class ServerSession
    {
        public const int DefaultMaxRemotePlayers = 5; // R1: up to 6 players including the host
        public const int ChunkSize = 64 * 1024;

        private readonly ITransport _transport;
        private readonly VersionInfo _version;
        private readonly IWorldSource _worldSource;
        private readonly ILog _log;
        private readonly int _maxRemotePlayers;
        private readonly Dictionary<int, RemotePlayer> _players = new Dictionary<int, RemotePlayer>();
        private bool _captureInProgress;

        private static readonly TimeSpan RejectDisconnectDelay = TimeSpan.FromSeconds(2);
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<(int PeerId, TimeSpan At)> _pendingDisconnects = new List<(int PeerId, TimeSpan At)>();

        public string SessionName { get; }

        public event Action<RemotePlayer> PlayerJoined;
        public event Action<RemotePlayer, string> PlayerLeft;

        public ServerSession(ITransport transport, VersionInfo version, IWorldSource worldSource, string sessionName,
                             ILog log = null, int maxRemotePlayers = DefaultMaxRemotePlayers)
        {
            _transport = transport;
            _version = version;
            _worldSource = worldSource;
            SessionName = sessionName;
            _log = log ?? NullLog.Instance;
            _maxRemotePlayers = maxRemotePlayers;

            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.DataReceived += OnDataReceived;
        }

        public IReadOnlyCollection<RemotePlayer> Players => _players.Values;

        public bool Start(int port)
        {
            bool started = _transport.StartServer(port);
            _log.Info(started ? $"Server listening on port {_transport.LocalPort}" : $"Server failed to bind port {port}");
            return started;
        }

        public void Poll()
        {
            _transport.Poll();

            for (int i = _pendingDisconnects.Count - 1; i >= 0; i--)
            {
                if (_clock.Elapsed >= _pendingDisconnects[i].At)
                {
                    _transport.Disconnect(_pendingDisconnects[i].PeerId);
                    _pendingDisconnects.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// A rejected client disconnects by itself; this is the fallback. Disconnecting immediately
        /// could drop the queued Reject message.
        /// </summary>
        private void DisconnectLater(int peerId) =>
            _pendingDisconnects.Add((peerId, _clock.Elapsed + RejectDisconnectDelay));

        public void Stop() => _transport.Stop();

        private void OnPeerConnected(int peerId)
        {
            _players[peerId] = new RemotePlayer { PeerId = peerId, State = RemotePlayerState.Handshaking };
            _log.Info($"Peer {peerId} connected, waiting for Hello");
        }

        private void OnPeerDisconnected(int peerId, string reason)
        {
            if (!_players.TryGetValue(peerId, out RemotePlayer player)) return;
            _players.Remove(peerId);
            _log.Info($"Peer {peerId} ({player.Name}) disconnected: {reason}");
            if (player.State == RemotePlayerState.InGame)
            {
                PlayerLeft?.Invoke(player, reason);
            }
        }

        private void OnDataReceived(int peerId, NetDataReader reader)
        {
            if (!_players.TryGetValue(peerId, out RemotePlayer player)) return;

            IMessage message;
            try
            {
                message = MessageCodec.Decode(reader);
            }
            catch (Exception ex)
            {
                _log.Error($"Bad message from peer {peerId}, disconnecting", ex);
                _transport.Disconnect(peerId);
                return;
            }

            switch (message)
            {
                case Hello hello when player.State == RemotePlayerState.Handshaking:
                    HandleHello(player, hello);
                    break;
                case ClientReady _ when player.State == RemotePlayerState.Loading:
                    player.State = RemotePlayerState.InGame;
                    _log.Info($"Player '{player.Name}' (slot {player.Slot}) is in the game");
                    PlayerJoined?.Invoke(player);
                    break;
                default:
                    _log.Error($"Unexpected {message.Type} from peer {peerId} in state {player.State}");
                    break;
            }
        }

        private void HandleHello(RemotePlayer player, Hello hello)
        {
            Reject reject = _version.CheckClient(hello);
            if (reject == null && _players.Values.Any(p => p != player && p.PlayerId == hello.PlayerId))
            {
                reject = new Reject { Reason = RejectReason.DuplicatePlayer, Details = hello.PlayerId };
            }

            int slot = reject == null ? AllocateSlot() : -1;
            if (reject == null && slot < 0)
            {
                reject = new Reject { Reason = RejectReason.SessionFull, Details = $"max {_maxRemotePlayers + 1} players" };
            }

            if (reject != null)
            {
                _log.Info($"Rejecting '{hello.PlayerName}': {reject.Reason} ({reject.Details})");
                Send(player.PeerId, reject);
                _players.Remove(player.PeerId);
                DisconnectLater(player.PeerId);
                return;
            }

            player.PlayerId = hello.PlayerId;
            player.Name = hello.PlayerName;
            player.Slot = slot;
            player.State = RemotePlayerState.AwaitingWorld;
            _log.Info($"Accepted '{player.Name}' ({player.PlayerId}) in slot {slot}");
            Send(player.PeerId, new Welcome { Slot = slot, SessionName = SessionName });
            RequestWorldCapture();
        }

        private int AllocateSlot()
        {
            for (int slot = 1; slot <= _maxRemotePlayers; slot++)
            {
                if (_players.Values.All(p => p.Slot != slot)) return slot;
            }
            return -1;
        }

        /// <summary>One capture serves every player waiting at that moment.</summary>
        private void RequestWorldCapture()
        {
            if (_captureInProgress) return;
            _captureInProgress = true;
            _worldSource.CaptureWorld(OnWorldCaptured);
        }

        private void OnWorldCaptured(byte[] world, string worldId)
        {
            _captureInProgress = false;
            List<RemotePlayer> waiting = _players.Values.Where(p => p.State == RemotePlayerState.AwaitingWorld).ToList();

            if (world == null)
            {
                _log.Error("World capture failed");
                foreach (RemotePlayer player in waiting)
                {
                    Send(player.PeerId, new Reject { Reason = RejectReason.WorldUnavailable, Details = "host could not save the world" });
                    _players.Remove(player.PeerId);
                    DisconnectLater(player.PeerId);
                }
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            uint crc = Crc32.Compute(world);
            byte[] compressed = Compression.Deflate(world);
            int chunkCount = (compressed.Length + ChunkSize - 1) / ChunkSize;
            var begin = new WorldBegin
            {
                WorldId = worldId ?? "",
                TotalBytes = compressed.Length,
                UncompressedBytes = world.Length,
                ChunkCount = chunkCount,
                Crc32 = crc,
            };
            _log.Info($"Sending world '{begin.WorldId}' ({world.Length:N0} bytes, compressed to {compressed.Length:N0} in {sw.ElapsedMilliseconds} ms, " +
                      $"{chunkCount} chunks) to {waiting.Count} player(s)");
            world = compressed;

            // Encode each chunk once and reuse it for every waiting player.
            var encoded = new List<NetDataWriter> { MessageCodec.Encode(begin) };
            for (int i = 0; i < chunkCount; i++)
            {
                int offset = i * ChunkSize;
                var data = new byte[Math.Min(ChunkSize, world.Length - offset)];
                Buffer.BlockCopy(world, offset, data, 0, data.Length);
                encoded.Add(MessageCodec.Encode(new WorldChunk { Index = i, Data = data }));
            }

            foreach (RemotePlayer player in waiting)
            {
                foreach (NetDataWriter writer in encoded)
                {
                    _transport.Send(player.PeerId, writer, Delivery.ReliableOrdered);
                }
                player.State = RemotePlayerState.Loading;
            }
        }

        private void Send(int peerId, IMessage message) =>
            _transport.Send(peerId, MessageCodec.Encode(message), Delivery.ReliableOrdered);
    }
}

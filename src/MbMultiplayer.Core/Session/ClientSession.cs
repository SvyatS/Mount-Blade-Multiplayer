using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Transport;
using System;
using LiteNetLib.Utils;

namespace MbMultiplayer.Core.Session
{
    public enum ClientState
    {
        Idle,
        Connecting,
        Handshaking,
        CreatingCharacter,
        Downloading,
        Loading,
        InGame,
        Rejected,
        Disconnected,
    }

    /// <summary>
    /// Client side of a session: connect, send Hello, receive the world, report Ready.
    /// Not thread-safe; drive it from one thread via <see cref="Poll"/>.
    /// </summary>
    public sealed class ClientSession
    {
        /// <summary>Upper bound for a world snapshot; a campaign is ~33 MB uncompressed.</summary>
        public const int MaxWorldBytes = 512 * 1024 * 1024;

        private readonly ITransport _transport;
        private readonly VersionInfo _version;
        private readonly ILog _log;
        private int _serverPeer = -1;
        private bool _stopRequested;

        private WorldBegin _worldHeader;
        private byte[] _worldBuffer;
        private int _chunksReceived;

        public string PlayerId { get; }
        public string PlayerName { get; }
        public ClientState State { get; private set; } = ClientState.Idle;
        public int Slot { get; private set; } = -1;
        public string SessionName { get; private set; } = "";
        public Reject RejectInfo { get; private set; }

        /// <summary>This player's hero in the received world (Hero.StringId).</summary>
        public string HeroId { get; private set; } = "";

        /// <summary>0..1 while downloading the world.</summary>
        public float DownloadProgress => _worldHeader == null || _worldHeader.ChunkCount == 0 ? 0f : (float)_chunksReceived / _worldHeader.ChunkCount;

        public event Action<ClientState> StateChanged;

        /// <summary>Messages from the server, once in the game, that are not part of the session protocol.</summary>
        public event Action<IMessage> GameMessage;

        public void Send(IMessage message, Delivery delivery)
        {
            if (_serverPeer >= 0)
            {
                _transport.Send(_serverPeer, MessageCodec.Encode(message), delivery);
            }
        }

        /// <summary>The complete, verified world snapshot (bytes, world id). Load it, then call <see cref="ReportLoaded"/>.</summary>
        public event Action<byte[], string> WorldReceived;

        public ClientSession(ITransport transport, VersionInfo version, string playerId, string playerName, ILog log = null)
        {
            _transport = transport;
            _version = version;
            PlayerId = playerId;
            PlayerName = playerName;
            _log = log ?? NullLog.Instance;

            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.DataReceived += OnDataReceived;
        }

        public void Connect(string host, int port)
        {
            SetState(ClientState.Connecting);
            _log.Info($"Connecting to {host}:{port}");
            _transport.StartClient(host, port);
        }

        public void Poll()
        {
            _transport.Poll();
            // Stopping the transport from inside its own event dispatch is unsafe; do it after polling.
            if (_stopRequested)
            {
                _stopRequested = false;
                _transport.Stop();
            }
        }

        public void Disconnect()
        {
            // Explicit disconnect first: it sends the shutdown packet, so the server frees the slot
            // immediately instead of waiting for the connection timeout.
            if (_serverPeer >= 0)
            {
                _transport.Disconnect(_serverPeer);
            }
            _transport.Stop();
            if (State != ClientState.Rejected) SetState(ClientState.Disconnected);
        }

        /// <summary>Answer to <see cref="ClientState.CreatingCharacter"/>.</summary>
        public void SubmitCharacter(CharacterSpec spec)
        {
            if (State != ClientState.CreatingCharacter) return;
            Send(new CreateCharacter { Spec = spec });
            SetState(ClientState.Downloading);
        }

        /// <summary>Call after the received world has been loaded.</summary>
        public void ReportLoaded()
        {
            if (State != ClientState.Loading) return;
            Send(new ClientReady());
            SetState(ClientState.InGame);
        }

        private void OnPeerConnected(int peerId)
        {
            _serverPeer = peerId;
            SetState(ClientState.Handshaking);
            Send(new Hello
            {
                ProtocolVersion = _version.ProtocolVersion,
                ModVersion = _version.ModVersion,
                GameVersion = _version.GameVersion,
                Modules = _version.Modules,
                PlayerId = PlayerId,
                PlayerName = PlayerName,
            });
        }

        private void OnPeerDisconnected(int peerId, string reason)
        {
            if (peerId != _serverPeer && _serverPeer >= 0) return;
            _log.Info($"Disconnected from server: {reason}");
            _serverPeer = -1;
            if (State != ClientState.Rejected) SetState(ClientState.Disconnected);
        }

        private void OnDataReceived(int peerId, NetDataReader reader)
        {
            IMessage message;
            try
            {
                message = MessageCodec.Decode(reader);
            }
            catch (Exception ex)
            {
                _log.Error("Bad message from server", ex);
                return;
            }

            switch (message)
            {
                case Welcome welcome:
                    Slot = welcome.Slot;
                    SessionName = welcome.SessionName;
                    _log.Info($"Welcome to '{SessionName}', slot {Slot}{(welcome.NeedsCharacter ? ", character creation required" : "")}");
                    SetState(welcome.NeedsCharacter ? ClientState.CreatingCharacter : ClientState.Downloading);
                    break;
                case Reject reject:
                    RejectInfo = reject;
                    _log.Info($"Rejected: {reject.Reason} ({reject.Details})");
                    SetState(ClientState.Rejected);
                    _stopRequested = true;
                    break;
                case WorldBegin begin when State == ClientState.Downloading:
                    if (begin.TotalBytes < 0 || begin.TotalBytes > MaxWorldBytes || begin.UncompressedBytes < 0 || begin.UncompressedBytes > MaxWorldBytes)
                    {
                        _log.Error($"World size out of range: {begin.TotalBytes:N0} / {begin.UncompressedBytes:N0} bytes");
                        _stopRequested = true;
                        SetState(ClientState.Disconnected);
                        break;
                    }
                    _worldHeader = begin;
                    HeroId = begin.HeroId;
                    _worldBuffer = new byte[begin.TotalBytes];
                    _chunksReceived = 0;
                    _log.Info($"Receiving world '{begin.WorldId}': {begin.TotalBytes:N0} bytes in {begin.ChunkCount} chunks");
                    CompleteWorldIfDone();
                    break;
                case WorldChunk chunk when State == ClientState.Downloading && _worldHeader != null:
                    long offset = (long)chunk.Index * ServerSession.ChunkSize;
                    if (chunk.Index < 0 || offset + chunk.Data.Length > _worldBuffer.Length)
                    {
                        _log.Error($"World chunk {chunk.Index} out of range");
                        _stopRequested = true;
                        SetState(ClientState.Disconnected);
                        break;
                    }
                    Buffer.BlockCopy(chunk.Data, 0, _worldBuffer, chunk.Index * ServerSession.ChunkSize, chunk.Data.Length);
                    _chunksReceived++;
                    CompleteWorldIfDone();
                    break;
                default:
                    if (State == ClientState.InGame && GameMessage != null)
                    {
                        GameMessage(message);
                    }
                    else
                    {
                        _log.Error($"Unexpected {message.Type} in state {State}");
                    }
                    break;
            }
        }

        private void CompleteWorldIfDone()
        {
            if (_chunksReceived < _worldHeader.ChunkCount) return;

            byte[] world;
            try
            {
                world = Compression.Inflate(_worldBuffer, _worldHeader.UncompressedBytes);
            }
            catch (Exception ex)
            {
                _log.Error("World decompression failed", ex);
                _stopRequested = true;
                SetState(ClientState.Disconnected);
                return;
            }
            _worldBuffer = null;

            uint crc = Crc32.Compute(world);
            if (crc != _worldHeader.Crc32)
            {
                _log.Error($"World checksum mismatch: expected {_worldHeader.Crc32:X8}, got {crc:X8}");
                _stopRequested = true;
                SetState(ClientState.Disconnected);
                return;
            }

            _log.Info($"World received and verified ({_worldHeader.TotalBytes:N0} → {world.Length:N0} bytes)");
            SetState(ClientState.Loading);
            WorldReceived?.Invoke(world, _worldHeader.WorldId);
        }

        private void Send(IMessage message)
        {
            if (_serverPeer >= 0)
            {
                _transport.Send(_serverPeer, MessageCodec.Encode(message), Delivery.ReliableOrdered);
            }
        }

        private void SetState(ClientState state)
        {
            if (State == state) return;
            State = state;
            StateChanged?.Invoke(state);
        }
    }
}

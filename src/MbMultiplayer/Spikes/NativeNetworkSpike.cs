using LiteNetLib;
using LiteNetLib.Utils;
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;
using TaleWorlds.PlayerServices;

namespace MbMultiplayer.Spikes
{
    /// <summary>
    /// Spike S3a. Can a regular game client host the engine's own network layer (GameNetwork,
    /// GameType.MultiClientServer) and accept a second client? If yes, live battles can reuse the
    /// engine's agent replication instead of a custom one.
    ///
    /// Enabled by MBMP_S3=server|client. Runs in the main menu. LiteNetLib (port 7777) is the side
    /// channel that hands the client its player index + session key, like the official lobby does.
    /// </summary>
    internal static class NativeNetworkSpike
    {
        private const int GamePort = 9999;
        private const int SidePort = 7777;
        private const string SideKey = "mbmp-s3";

        private static readonly MethodInfo GameNetworkTick =
            typeof(GameNetwork).GetMethod("Tick", BindingFlags.Static | BindingFlags.NonPublic);

        private static readonly string Role = Environment.GetEnvironmentVariable("MBMP_S3");
        private static string _role;
        private static NetManager _side;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double _nextReport;
        private static int _reports;
        private static double _readySince = -1;
        private static double _nextSideConnect = -1;
        private static bool _slotReceived;

        /// <summary>
        /// Starts once a campaign is on the map: GameNetwork.InitializeCompressionInfos needs the
        /// object manager, and battles will run inside a campaign anyway.
        /// </summary>
        private static void TryStartWhenReady()
        {
            if (Role != "server" && Role != "client") return;

            bool ready = TaleWorlds.CampaignSystem.Campaign.Current != null
                         && GameStateManager.Current?.ActiveState is TaleWorlds.CampaignSystem.GameState.MapState;
            double now = Clock.Elapsed.TotalSeconds;
            if (!ready)
            {
                _readySince = -1;
                return;
            }
            if (_readySince < 0) _readySince = now;
            if (now - _readySince < 3) return;

            _role = Role;
            Start();
        }

        private static void Start()
        {
            try
            {
                InitializeGameNetwork();

                var listener = new EventBasedNetListener();
                _side = new NetManager(listener) { AutoRecycle = true };
                listener.NetworkReceiveEvent += OnSideReceive;

                if (_role == "server")
                {
                    GameNetwork.StartMultiplayerOnServer(GamePort);
                    ModLog.Info($"[S3] StartMultiplayerOnServer({GamePort}) ok. GameType={MBCommon.CurrentGameType}, IsServer={GameNetwork.IsServer}");

                    var hostInfo = new PlayerConnectionInfo(new PlayerId(Guid.NewGuid())) { Name = "Host" };
                    var hostPeer = GameNetwork.AddNewPlayerOnServer(hostInfo, serverPeer: true, isAdmin: true) as NetworkCommunicator;
                    ModLog.Info($"[S3] Server peer added: index={hostPeer?.Index}, MyPeer={GameNetwork.MyPeer?.UserName}");

                    listener.ConnectionRequestEvent += r => r.AcceptIfKey(SideKey);
                    _side.Start(SidePort);
                    ModLog.Show($"S3 server: GameNetwork on {GamePort}, side channel on {SidePort}");
                }
                else
                {
                    listener.PeerConnectedEvent += peer =>
                    {
                        var w = new NetDataWriter();
                        w.Put("join");
                        w.Put("Client");
                        peer.Send(w, DeliveryMethod.ReliableOrdered);
                        ModLog.Info("[S3] Side channel connected, join request sent");
                    };
                    // The host may still be loading its campaign: retry until the side channel connects.
                    listener.PeerDisconnectedEvent += (peer, info) =>
                    {
                        if (!_slotReceived) _nextSideConnect = Clock.Elapsed.TotalSeconds + 2;
                    };
                    _side.Start();
                    _nextSideConnect = 0;
                    ModLog.Show("S3 client: requesting a slot from the host");
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("[S3] Start failed", ex);
                ModLog.Show("S3 start failed, see log");
            }
        }

        /// <summary>
        /// In single player the Multiplayer module is not loaded, so nobody calls GameNetwork.Initialize.
        /// </summary>
        private static void InitializeGameNetwork()
        {
            if (GameNetwork.NetworkPeers != null)
            {
                ModLog.Info("[S3] GameNetwork already initialized");
                return;
            }
            try
            {
                // Needs MBObjectManager (cultures), which only exists once a game is running. Agent and
                // culture messages need it; plain connection setup in the main menu does not.
                GameNetwork.InitializeCompressionInfos();
            }
            catch (Exception ex)
            {
                ModLog.Info($"[S3] InitializeCompressionInfos skipped (no game running): {ex.GetType().Name}");
            }
            GameNetwork.Initialize(new SpikeGameNetworkHandler());
            ModLog.Info("[S3] GameNetwork initialized with spike handler");
        }

        private static void OnSideReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
        {
            string type = reader.GetString();
            try
            {
                if (type == "join" && _role == "server")
                {
                    string name = reader.GetString();
                    var info = new PlayerConnectionInfo(new PlayerId(Guid.NewGuid())) { Name = name };
                    var communicator = GameNetwork.AddNewPlayerOnServer(info, serverPeer: false, isAdmin: false) as NetworkCommunicator;
                    ModLog.Info($"[S3] Slot for '{name}': index={communicator?.Index}, sessionKey={communicator?.SessionKey}");

                    var w = new NetDataWriter();
                    w.Put("slot");
                    w.Put(communicator?.Index ?? -1);
                    w.Put(communicator?.SessionKey ?? 0);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                else if (type == "slot" && _role == "client")
                {
                    int index = reader.GetInt();
                    int sessionKey = reader.GetInt();
                    _slotReceived = true;
                    ModLog.Info($"[S3] Got slot index={index}, sessionKey={sessionKey}; StartMultiplayerOnClient");
                    string address = Environment.GetEnvironmentVariable("MBMP_S3_ADDRESS") ?? "127.0.0.1";
                    ModLog.Info($"[S3] Connecting GameNetwork to {address}:{GamePort}");
                    GameNetwork.StartMultiplayerOnClient(address, GamePort, sessionKey, index);
                    ModLog.Info($"[S3] StartMultiplayerOnClient returned. GameType={MBCommon.CurrentGameType}, IsClient={GameNetwork.IsClient}");
                }
            }
            catch (Exception ex)
            {
                ModLog.Error($"[S3] Handling '{type}' failed", ex);
            }
        }

        public static void Tick(float dt)
        {
            if (_role == null)
            {
                TryStartWhenReady();
                return;
            }
            _side?.PollEvents();

            if (_nextSideConnect >= 0 && Clock.Elapsed.TotalSeconds >= _nextSideConnect)
            {
                _nextSideConnect = -1;
                _side.Connect("127.0.0.1", SidePort, SideKey);
            }

            try
            {
                if (GameNetwork.IsMultiplayer)
                {
                    GameNetworkTick?.Invoke(null, new object[] { dt });
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("[S3] GameNetwork.Tick failed", ex);
            }

            double now = Clock.Elapsed.TotalSeconds;
            if (now >= _nextReport && _reports < 30)
            {
                _nextReport = now + 2;
                _reports++;
                Report();
            }
        }

        private static void Report()
        {
            if (GameNetwork.NetworkPeers == null) return;
            try
            {
                string peers = GameNetwork.NetworkPeers == null
                    ? "n/a"
                    : string.Join("; ", GameNetwork.NetworkPeers.Select(p =>
                        $"#{p.Index} {p.UserName} server={p.IsServerPeer} mine={p.IsMine} active={p.IsConnectionActive} synced={p.IsSynchronized} ping={p.AveragePingInMilliseconds:F0}"));
                string udp = GameNetwork.IsClient ? $"sinceLastUdpPacket={GameNetwork.ElapsedTimeSinceLastUdpPacketArrived():F1}s, myPeerReady={GameNetwork.IsMyPeerReady}, " : "";
                ModLog.Info($"[S3] {_role}: {udp}GameType={MBCommon.CurrentGameType}, MyPeer={GameNetwork.MyPeer?.UserName ?? "-"}, " +
                            $"peers={GameNetwork.NetworkPeerCount}: {peers}");
            }
            catch (Exception ex)
            {
                ModLog.Error("[S3] Report failed", ex);
            }
        }

        public static void Stop()
        {
            _side?.Stop();
        }

        private sealed class SpikeGameNetworkHandler : IGameNetworkHandler
        {
            public void OnNewPlayerConnect(PlayerConnectionInfo info, NetworkCommunicator peer) =>
                ModLog.Info($"[S3] handler: OnNewPlayerConnect {info?.Name} #{peer?.Index}");

            public void OnInitialize() => ModLog.Info("[S3] handler: OnInitialize");

            public void OnPlayerConnectedToServer(NetworkCommunicator peer) =>
                ModLog.Info($"[S3] handler: OnPlayerConnectedToServer {peer?.UserName} #{peer?.Index}");

            public void OnPlayerDisconnectedFromServer(NetworkCommunicator peer) =>
                ModLog.Info($"[S3] handler: OnPlayerDisconnectedFromServer {peer?.UserName} #{peer?.Index}");

            public void OnDisconnectedFromServer() => ModLog.Info("[S3] handler: OnDisconnectedFromServer");

            public void OnStartMultiplayer() => ModLog.Info("[S3] handler: OnStartMultiplayer");

            public void OnStartReplay() { }

            public void OnEndMultiplayer() => ModLog.Info("[S3] handler: OnEndMultiplayer");

            public void OnEndReplay() { }

            public void OnHandleConsoleCommand(string command) { }
        }
    }
}

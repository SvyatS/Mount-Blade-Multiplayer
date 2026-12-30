using MbMultiplayer.Core;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Core.Transport;
using MbMultiplayer.Replication;
using MbMultiplayer.Replication.State;
using SandBox;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.SaveSystem;

namespace MbMultiplayer.Session
{
    internal enum CoopRole
    {
        None,
        Host,
        Client,
    }

    /// <summary>
    /// Game-side owner of the session (M1): hosting from a save, joining by address, world transfer.
    /// Everything runs on the main thread from <see cref="Tick"/>.
    /// </summary>
    internal static class CoopSession
    {
        public const int DefaultPort = 7777;
        private static readonly string ConnectionKey = "mbmp/" + LocalPlayer.ModVersion;
        private static readonly ILog Log = new ModLogAdapter();

        private static ServerSession _server;
        private static ClientSession _client;
        private static HostReplicator _hostReplicator;
        private static ClientReplicator _clientReplicator;
        private static HostStateReplicator _stateReplicator;
        private static ClientStateApplier _stateApplier;

        /// <summary>For diagnostics (digest log).</summary>
        public static string ClientStateStats => _stateApplier?.Stats ?? "no state channel";

        /// <summary>Client: the state channel, for test scenarios (null before entering the game).</summary>
        internal static ClientStateApplier ClientStateChannel => _stateApplier;
        private static ITransport _transport;

        private static bool _hostStartPending;
        private static Action<byte[], string> _pendingCapture;
        private static byte[] _pendingWorld;
        private static bool _clientLoadStarted;
        private static string _resetReason;

        public static CoopRole Role { get; private set; }

        private static bool IsOnCampaignMap =>
            Campaign.Current != null && GameStateManager.Current?.ActiveState is MapState;

        private static bool IsInMainMenu => GameStateManager.Current?.ActiveState is InitialState;

        // ---------------------------------------------------------------- Host

        /// <summary>Loads the save, then opens the server once the campaign map is up.</summary>
        public static void HostFromSave(SaveGameFileInfo save, bool skipCompatibilityPrompts = false)
        {
            if (Role != CoopRole.None) return;
            Role = CoopRole.Host;
            _hostStartPending = true;
            ModLog.Info($"[Session] Hosting from save '{save.Name}'");

            if (skipCompatibilityPrompts)
            {
                MBGameManager.StartNewGame(new SandBoxGameManager(MBSaveLoad.LoadSaveGameData(save.Name)));
            }
            else
            {
                SandBoxSaveHelper.TryLoadSave(save,
                    loadResult => MBGameManager.StartNewGame(new SandBoxGameManager(loadResult)),
                    () => Reset("host load cancelled"));
            }
        }

        private static void StartServer()
        {
            _hostStartPending = false;
            _transport = new LiteNetTransport(ConnectionKey);
            string sessionName = $"{Hero.MainHero?.Name}";
            _server = new ServerSession(_transport, LocalPlayer.Version, new HostWorldSource(), new HostPlayerDirectory(), sessionName, Log)
            {
                HostPlayerId = LocalPlayer.PlayerId,
            };

            CoopPlayersBehavior players = CoopPlayersBehavior.Current;
            if (players.FindHero(LocalPlayer.PlayerId) == null)
            {
                players.Assign(LocalPlayer.PlayerId, Hero.MainHero);
            }
            players.TakeControlOfRemoteParties();
            _server.PlayerJoined += p =>
            {
                ModLog.Show($"{p.Name} joined (slot {p.Slot})");
                _hostReplicator?.AddPlayer(p);
                _stateReplicator?.OnPlayerJoined(p);
            };
            _server.PlayerLeft += (p, reason) =>
            {
                ModLog.Show($"{p.Name} left: {reason}");
                _hostReplicator?.RemovePlayer(p);
                _stateReplicator?.OnPlayerLeft(p);
                RemotePlayers.OnPlayerLeft(p.HeroId);
            };
            _server.WorldSent += p => _stateReplicator?.OnWorldSent(p);
            _server.GameMessage += (p, m) =>
            {
                switch (m)
                {
                    case Core.Replication.CheckDetailRequest request:
                        _stateReplicator?.OnDetailRequest(p, request);
                        break;
                    case Core.Replication.BehaviorRepairRequest repair:
                        _stateReplicator?.OnBehaviorRepairRequest(p, repair);
                        break;
                    case Core.Commands.MoveParty move:
                        Commands.HostCommands.OnMove(p, move);
                        break;
                    case Core.Commands.SettlementCommand settlement:
                        Commands.HostCommands.OnSettlement(p, settlement);
                        break;
                    case Core.Commands.InventoryCommand inventory:
                        Commands.HostCommands.OnInventory(p, inventory, reply => _server?.Send(p, reply));
                        break;
                    case Core.Commands.PartyScreenCommand partyScreen:
                        Commands.HostCommands.OnPartyScreen(p, partyScreen, reply => _server?.Send(p, reply));
                        break;
                    case Core.Commands.ConversationCommand line:
                        Commands.HostCommands.OnConversation(p, line, reply => _server?.Send(p, reply));
                        break;
                    case Core.Commands.DevelopmentCommand development:
                        Commands.HostCommands.OnDevelopment(p, development, reply => _server?.Send(p, reply));
                        break;
                    case Core.Commands.ClanCommand clan:
                        Commands.HostCommands.OnClan(p, clan, reply => _server?.Send(p, reply));
                        break;
                    case Core.Commands.PartyMeeting meeting:
                        Commands.HostCommands.OnMeeting(p, meeting);
                        break;
                    case Core.Commands.CaptivityMessage captivity:
                        Commands.HostCommands.OnCaptivity(p, captivity);
                        break;
                    case Core.Commands.EncounterChoice choice:
                        Commands.HostCommands.OnEncounter(p, choice);
                        break;
                    case Core.Commands.PlayerBusy busy:
                        Commands.HostCommands.OnBusy(p, busy);
                        break;
                    case Core.Commands.RecruitCommand recruit:
                        Commands.HostCommands.OnRecruit(p, recruit, reply => _server?.Send(p, reply));
                        break;
                    case Core.Battle.IBattleMessage battle:
                        BattleMessage?.Invoke(battle);
                        break;
                    case Core.Commands.ArmyCommand army:
                        Commands.HostCommands.OnArmy(p, army, reply => _server?.Send(p, reply));
                        break;
                }
            };

            if (_server.Start(DefaultPort))
            {
                _hostReplicator = new HostReplicator(_server);
                _stateReplicator = new HostStateReplicator(_server);
                ModLog.Show($"Co-op server is open on port {DefaultPort}");
            }
            else
            {
                ModLog.Show($"Could not open port {DefaultPort}");
                Reset("server start failed");
            }
        }

        /// <summary>Host: a command changed these objects; replicate them now rather than when the sweep gets there.</summary>
        public static void Touch(IEnumerable<object> objects) => _stateReplicator?.Touch(objects);

        /// <summary>Host: sends a message to the player playing this hero, if they are in the game.</summary>
        public static void SendToHero(Hero hero, IMessage message)
        {
            RemotePlayer player = _server?.Players.FirstOrDefault(p => p.HeroId == hero?.StringId && p.State == RemotePlayerState.InGame);
            if (player != null) _server.Send(player, message);
        }

        /// <summary>Host: the player of this hero is connected and in the game.</summary>
        public static bool IsInGame(Hero hero) =>
            hero != null && _server != null && _server.Players.Any(p => p.HeroId == hero.StringId && p.State == RemotePlayerState.InGame);

        /// <summary>A live battle's message from another player (S6; M4 builds on it).</summary>
        internal static event Action<Core.Battle.IBattleMessage> BattleMessage;

        /// <summary>Sends a live battle's message: the host to every player in the game, a client to the host.</summary>
        /// <returns>Bytes sent in total.</returns>
        internal static int SendBattle(Core.Battle.IBattleMessage message, Delivery delivery)
        {
            if (Role == CoopRole.Client)
            {
                _client?.Send(message, delivery);
                return 0;
            }
            int bytes = 0;
            if (_server == null) return 0;
            foreach (RemotePlayer player in _server.Players.Where(p => p.State == RemotePlayerState.InGame).ToList())
            {
                bytes += _server.SendCounted(player, message, delivery);
            }
            return bytes;
        }

        /// <summary>Defers captures until the host is on the campaign map (no saving inside missions).</summary>
        private sealed class HostWorldSource : IWorldSource
        {
            public void CaptureWorld(Action<byte[], string> onCaptured) => _pendingCapture = onCaptured;
        }

        /// <summary>Hero lookups are immediate; hero creation waits for the campaign map, like captures.</summary>
        private sealed class HostPlayerDirectory : IPlayerDirectory
        {
            public string FindHero(string playerId)
            {
                Hero hero = CoopPlayersBehavior.Current?.FindHero(playerId);
                // A dead hero means a new character for now; heirs come with M3.
                return hero != null && hero.IsAlive ? hero.StringId : null;
            }

            public void CreateHero(string playerId, CharacterSpec spec, Action<string, string> onDone) =>
                _pendingHeroCreations.Enqueue((playerId, spec, onDone));
        }

        private static readonly Queue<(string PlayerId, CharacterSpec Spec, Action<string, string> OnDone)> _pendingHeroCreations =
            new Queue<(string, CharacterSpec, Action<string, string>)>();

        private static void CreatePendingHeroes()
        {
            while (_pendingHeroCreations.Count > 0)
            {
                var (playerId, spec, onDone) = _pendingHeroCreations.Dequeue();
                Hero hero = null;
                string error;
                try
                {
                    hero = PlayerHeroFactory.Create(spec, out error);
                }
                catch (Exception ex)
                {
                    error = "hero creation failed: " + ex.Message;
                    ModLog.Error("[Players] Hero creation failed", ex);
                }

                if (hero != null)
                {
                    CoopPlayersBehavior.Current.Assign(playerId, hero);
                    RemotePlayers.Refresh();
                    ModLog.Show($"{spec.Name} of clan {spec.ClanName} has entered Calradia");
                }
                onDone(hero?.StringId, error);
            }
        }

        // ---------------------------------------------------------------- Client

        public static void Join(string host, int port)
        {
            if (Role != CoopRole.None) return;
            Role = CoopRole.Client;
            _transport = new LiteNetTransport(ConnectionKey);
            _client = new ClientSession(_transport, LocalPlayer.Version, LocalPlayer.PlayerId, LocalPlayer.Name, Log);
            _client.StateChanged += OnClientStateChanged;
            _client.WorldReceived += (bytes, id) => _pendingWorld = bytes;
            _clientReplicator = new ClientReplicator();
            _client.GameMessage += m =>
            {
                if (m is Core.Replication.StateBatch || m is Core.Replication.StateCheck || m is Core.Replication.CheckDetail || m is Core.Replication.BehaviorCheck)
                {
                    // An open inventory or party screen works on the local world (Trade.ClientInventory,
                    // Screens.ClientPartyScreen): hold the host's state back until it is closed, keeping the order.
                    if (IsEditing || _heldState.Count > 0) _heldState.Enqueue(m);
                    else ApplyState(m);
                }
                else if (m is Core.Commands.CommandResult result)
                {
                    if (result.For == MessageType.RecruitCommand) Trade.ClientRecruitment.OnResult(result);
                    else if (result.For == MessageType.ArmyCommand) Armies.ClientArmy.OnResult(result);
                    else if (result.For == MessageType.PartyScreenCommand) Screens.ClientPartyScreen.OnResult(result);
                    else if (result.For == MessageType.DevelopmentCommand) Screens.ClientDevelopment.OnResult(result);
                    else if (result.For == MessageType.ClanCommand) Screens.ClientClan.OnResult(result);
                    else if (result.For == MessageType.ConversationCommand) Conversations.OnResult(result);
                    else Trade.ClientInventory.OnResult(result);
                }
                else if (m is Core.Commands.PlayerNotice notice) PlayerNotices.Show(notice);
                else if (m is Core.Commands.PartyMeeting meeting) ClientEncounters.OnMeeting(meeting);
                else if (m is Core.Commands.CaptivityMessage captivity) ClientCaptivity.OnMessage(captivity);
                else if (m is Core.Commands.EncounterOffer offer) ClientBattles.OnOffer(offer);
                else if (m is Core.Commands.EncounterResult outcome) ClientBattles.OnResult(outcome);
                else if (m is Core.Battle.IBattleMessage battle) BattleMessage?.Invoke(battle);
                else _clientReplicator?.OnMessage(m);
            };
            ModLog.Show($"Connecting to {host}:{port}...");
            _client.Connect(host, port);
        }

        private static readonly Queue<IMessage> _heldState = new Queue<IMessage>();

        private static bool IsEditing => Trade.ClientInventory.IsEditing || Screens.ClientPartyScreen.IsEditing;

        private static void ApplyState(IMessage m)
        {
            if (m is Core.Replication.StateBatch batch) _stateApplier?.Apply(batch);
            else if (m is Core.Replication.StateCheck check) _stateApplier?.Check(check);
            else if (m is Core.Replication.CheckDetail detail) _stateApplier?.OnDetail(detail);
            else if (m is Core.Replication.BehaviorCheck behaviors) _stateApplier?.Check(behaviors);
        }

        private static void ReleaseHeldState()
        {
            if (_heldState.Count == 0 || IsEditing) return;
            ModLog.Info($"[State] Applying {_heldState.Count} message(s) held back while a screen was open");
            while (_heldState.Count > 0) ApplyState(_heldState.Dequeue());
        }

        private static void OnClientStateChanged(ClientState state)
        {
            switch (state)
            {
                case ClientState.CreatingCharacter:
                    ModLog.Show($"Joined '{_client.SessionName}'. Create your character.");
                    CharacterCreationDialog.Show(
                        spec => _client?.SubmitCharacter(spec),
                        () => _client?.Disconnect());
                    break;
                case ClientState.Downloading:
                    ModLog.Show($"Joined '{_client.SessionName}', downloading the world...");
                    break;
                case ClientState.Rejected:
                    ModLog.Show($"Host refused: {_client.RejectInfo.Reason} ({_client.RejectInfo.Details})");
                    _resetReason = "rejected";
                    break;
                case ClientState.Disconnected:
                    ModLog.Show("Disconnected from host");
                    _resetReason = "disconnected";
                    // The local copy of the host's world is useless without the host.
                    _returnToMainMenu = Campaign.Current != null;
                    break;
            }
        }

        // ---------------------------------------------------------------- Tick

        public static void Tick(float dt)
        {
            try
            {
                switch (Role)
                {
                    case CoopRole.Host:
                        TickHost(dt);
                        break;
                    case CoopRole.Client:
                        TickClient(dt);
                        break;
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("[Session] Tick failed", ex);
            }

            // Deferred: resetting stops the transport, which must not happen inside its event dispatch.
            if (_resetReason != null)
            {
                string reason = _resetReason;
                _resetReason = null;
                Reset(reason);
            }

            if (_returnToMainMenu)
            {
                _returnToMainMenu = false;
                InformationManager.ShowInquiry(new InquiryData(
                    "Co-op", "The connection to the host was lost. Returning to the main menu.",
                    true, false, "OK", null, () => MBGameManager.EndGame(), null));
            }
        }

        private static bool _returnToMainMenu;

        /// <summary>Players currently in the game (host side).</summary>
        public static int PlayersInGame => _server?.Players.Count(p => p.State == RemotePlayerState.InGame) ?? 0;

        public static bool IsClientInGame => _client?.State == ClientState.InGame;

        /// <summary>The local game ended (back to the main menu): the session ends with it.</summary>
        public static void OnGameEnded()
        {
            if (Role == CoopRole.None) return;
            if (Role == CoopRole.Client) _client?.Disconnect();
            Reset(Role == CoopRole.Host ? "host left the game" : "client left the game");
        }

        private static void TickHost(float dt)
        {
            if (_hostStartPending)
            {
                if (IsOnCampaignMap) StartServer();
                return;
            }

            HostClock.Tick(dt);

            // The map screen starts the party AI as a background task after the frame; it runs until
            // the next campaign tick. The replicators read the world, so they must not run beside it.
            Campaign.Current?.WaitAsyncTasks();
            Patches.HostAiTickPatches.EnsureThought();
            _server?.Poll();
            if (Campaign.Current != null)
            {
                RemotePlayers.Tick();
                RemoteMeetings.Tick();
                RemoteBattles.Tick();
                RemoteCaptivity.Tick();
                _hostReplicator?.Tick();
                _stateReplicator?.Tick();
            }

            if (_pendingHeroCreations.Count > 0 && IsOnCampaignMap)
            {
                CreatePendingHeroes();
            }

            if (_pendingCapture != null && IsOnCampaignMap)
            {
                Action<byte[], string> callback = _pendingCapture;
                _pendingCapture = null;
                string worldId = Campaign.Current.UniqueGameId ?? "";
                _stateReplicator?.BeforeCapture();
                WorldSnapshot.Capture((bytes, graph) =>
                {
                    if (graph != null) _stateReplicator?.OnCaptured(graph);
                    callback(bytes, worldId); // sends the world; ServerSession.WorldSent fires inside
                });
            }
        }

        private static void TickClient(float dt)
        {
            _client?.Poll();
            if (_client == null) return;

            if (_pendingWorld != null && !_clientLoadStarted && IsInMainMenu)
            {
                _clientLoadStarted = true;
                byte[] world = _pendingWorld;
                _pendingWorld = null;
                ModLog.Show($"World received ({world.Length / 1024:N0} KB), loading...");
                if (!WorldSnapshot.StartLoading(world))
                {
                    ModLog.Show("Could not load the host's world");
                    _client.Disconnect();
                }
                return;
            }

            if (_client.State == ClientState.Loading && _clientLoadStarted && IsOnCampaignMap)
            {
                if (!PlayerBinding.IsBoundTo(_client.HeroId))
                {
                    ModLog.Show($"Could not take control of your hero: {_bindError ?? "binding did not happen"}");
                    _client.Disconnect();
                    return;
                }
                _client.ReportLoaded();
                ClientSession client = _client;
                Commands.ClientCommands.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                ClientEncounters.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                ClientCaptivity.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                ClientBattles.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Trade.ClientInventory.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Trade.ClientRecruitment.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Armies.ClientArmy.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Screens.ClientPartyScreen.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Screens.ClientDevelopment.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Screens.ClientClan.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                Conversations.Attach(command => client.Send(command, Delivery.ReliableOrdered));
                ModLog.Show($"You are {Hero.MainHero.Name} of clan {Clan.PlayerClan.Name} (slot {_client.Slot}).");
            }

            // The client never simulates (ClientSimulationPatches); it shows the host's world.
            if (_client.State == ClientState.InGame && Campaign.Current != null)
            {
                _clientReplicator?.Tick(dt);
                ReleaseHeldState();
                _stateApplier?.Tick();
                Commands.ClientCommands.Tick();
                ClientEncounters.Tick();
                ClientBattles.ReportBusy();
                Armies.ClientArmy.Tick();
                Screens.ClientClan.Tick();
            }
        }

        private static string _bindError;

        /// <summary>Called from the campaign's OnGameLoaded: the earliest safe moment to switch the main hero.</summary>
        public static void OnWorldLoaded()
        {
            if (Role != CoopRole.Client || _client == null || !_clientLoadStarted || _client.State != ClientState.Loading) return;

            // The numbering must be taken before anything local changes the world (binding below).
            Replication.WorldGraph graph = WorldSnapshot.CollectGraph("client after load");
            _stateApplier = graph != null ? new ClientStateApplier(graph) : null;
            if (_stateApplier != null)
            {
                ClientSession client = _client;
                _stateApplier.SendToHost = message => client.Send(message, Core.Transport.Delivery.ReliableOrdered);
            }
            _bindError = null;
            if (!PlayerBinding.BindOnLoad(_client.HeroId, out string error))
            {
                _bindError = error;
            }
        }

        private static void Reset(string reason)
        {
            ModLog.Info($"[Session] Reset: {reason}");
            Role = CoopRole.None;
            _server = null;
            _client = null;
            _hostReplicator = null;
            _clientReplicator = null;
            _stateReplicator = null;
            _stateApplier = null;
            _transport?.Stop();
            _transport = null;
            _hostStartPending = false;
            _pendingCapture = null;
            _pendingHeroCreations.Clear();
            _pendingWorld = null;
            _clientLoadStarted = false;
            RemoteMeetings.Clear();
            RemoteBattles.Clear();
            Commands.HostCommands.Clear();
            RemoteCaptivity.Clear();
            RemotePlayers.Clear();
            HostClock.Reset();
            Commands.ClientCommands.Attach(null);
            ClientEncounters.Attach(null);
            ClientCaptivity.Attach(null);
            ClientBattles.Attach(null);
            Trade.ClientInventory.Attach(null);
            Trade.ClientRecruitment.Attach(null);
            Armies.ClientArmy.Attach(null);
            Screens.ClientPartyScreen.Attach(null);
            Screens.ClientDevelopment.Attach(null);
            Screens.ClientClan.Attach(null);
            Conversations.Attach(null);
            _heldState.Clear();
            if (Campaign.Current != null)
            {
                Campaign.Current.SetTimeControlModeLock(false);
            }
        }

        public static void Shutdown() => Reset("shutdown");

        // ---------------------------------------------------------------- Main menu

        public static void AddMainMenuOptions()
        {
            Module.CurrentModule.AddInitialStateOption(new InitialStateOption(
                "MbMpHost", new TaleWorlds.Localization.TextObject("{=mbmp_host}Co-op: Host"), 3,
                ShowHostDialog, () => (Role != CoopRole.None, null)));
            Module.CurrentModule.AddInitialStateOption(new InitialStateOption(
                "MbMpJoin", new TaleWorlds.Localization.TextObject("{=mbmp_join}Co-op: Join"), 4,
                ShowJoinDialog, () => (Role != CoopRole.None, null)));
        }

        private static void ShowHostDialog()
        {
            SaveGameFileInfo[] saves = MBSaveLoad.GetSaveFiles();
            if (saves.Length == 0)
            {
                InformationManager.DisplayMessage(new InformationMessage("No saves to host"));
                return;
            }

            List<InquiryElement> elements = saves
                .Take(30)
                .Select(s => new InquiryElement(s, s.Name, null))
                .ToList();
            MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                "Co-op: Host", "Choose a save to host. Other players join with your IP and port " + DefaultPort + ".",
                elements, isExitShown: true, minSelectableOptionCount: 1, maxSelectableOptionCount: 1,
                "Host", "Cancel",
                selected => HostFromSave((SaveGameFileInfo)selected[0].Identifier),
                _ => { }));
        }

        private static void ShowJoinDialog()
        {
            InformationManager.ShowTextInquiry(new TextInquiryData(
                "Co-op: Join", "Host address (ip or ip:port)", true, true, "Join", "Cancel",
                input =>
                {
                    if (TryParseAddress(input, out string host, out int port))
                    {
                        Join(host, port);
                    }
                    else
                    {
                        InformationManager.DisplayMessage(new InformationMessage("Invalid address: " + input));
                    }
                },
                () => { },
                defaultInputText: "127.0.0.1:" + DefaultPort));
        }

        public static bool TryParseAddress(string input, out string host, out int port)
        {
            host = null;
            port = DefaultPort;
            if (string.IsNullOrWhiteSpace(input)) return false;
            string[] parts = input.Trim().Split(':');
            host = parts[0];
            return parts.Length == 1 || (parts.Length == 2 && int.TryParse(parts[1], out port) && port > 0 && port < 65536);
        }

        private sealed class ModLogAdapter : ILog
        {
            public void Info(string message) => ModLog.Info("[Net] " + message);

            public void Error(string message, Exception ex = null) => ModLog.Error("[Net] " + message, ex);
        }
    }
}

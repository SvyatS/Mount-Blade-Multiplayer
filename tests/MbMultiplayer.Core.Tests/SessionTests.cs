using MbMultiplayer.Core;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Core.Transport;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Xunit;

namespace MbMultiplayer.Core.Tests
{
    /// <summary>End-to-end session tests over real LiteNetLib sockets on loopback.</summary>
    public sealed class SessionTests : IDisposable
    {
        private const string Key = "test";
        private readonly List<Action> _pollers = new List<Action>();
        private readonly List<IDisposable> _disposables = new List<IDisposable>();

        private static VersionInfo Version(string mod = "v0.1.0", params string[] modules) => new VersionInfo
        {
            ModVersion = mod,
            GameVersion = "v1.4.8",
            Modules = modules.Length > 0 ? modules : new[] { "Native v1.4.8", "SandBox v1.4.8", "MbMultiplayer v0.1.0" },
        };

        private sealed class FakeWorld : IWorldSource
        {
            public byte[] Bytes;
            public int Captures;

            /// <summary>When true, captures complete only when <see cref="CompleteNext"/> is called.</summary>
            public bool Manual;
            private readonly Queue<Action<byte[], string>> _pending = new Queue<Action<byte[], string>>();

            public int PendingCount => _pending.Count;

            public void CaptureWorld(Action<byte[], string> onCaptured)
            {
                Captures++;
                if (Manual) _pending.Enqueue(onCaptured);
                else onCaptured(Bytes, "world-1");
            }

            public void CompleteNext() => _pending.Dequeue()(Bytes, "world-1");
        }

        /// <summary>Known players have heroes; others must create a character.</summary>
        private sealed class FakeDirectory : IPlayerDirectory
        {
            public readonly Dictionary<string, string> Heroes = new Dictionary<string, string>();
            public bool KnowEveryone = true;
            public string RefuseWith;
            public readonly List<CharacterSpec> Created = new List<CharacterSpec>();

            public string FindHero(string playerId) =>
                Heroes.TryGetValue(playerId, out string hero) ? hero : KnowEveryone ? "hero_" + playerId : null;

            public void CreateHero(string playerId, CharacterSpec spec, Action<string, string> onDone)
            {
                if (RefuseWith != null)
                {
                    onDone(null, RefuseWith);
                    return;
                }
                Created.Add(spec);
                Heroes[playerId] = "new_hero_" + playerId;
                onDone(Heroes[playerId], null);
            }
        }

        private static CharacterSpec ValidSpec() => new CharacterSpec { Name = "Aldric", ClanName = "Aldricings", CultureId = "vlandia", Age = 25 };

        private (ServerSession server, int port) StartServer(FakeWorld world, int maxRemote = ServerSession.DefaultMaxRemotePlayers,
                                                             FakeDirectory directory = null)
        {
            var transport = new LiteNetTransport(Key);
            _disposables.Add(transport);
            var server = new ServerSession(transport, Version(), world, directory ?? new FakeDirectory(), "Test session", maxRemotePlayers: maxRemote);
            Assert.True(server.Start(0));
            _pollers.Add(server.Poll);
            return (server, transport.LocalPort);
        }

        private ClientSession Connect(int port, string playerId, VersionInfo version = null)
        {
            var transport = new LiteNetTransport(Key);
            _disposables.Add(transport);
            var client = new ClientSession(transport, version ?? Version(), playerId, "Player " + playerId);
            _pollers.Add(client.Poll);
            client.Connect("127.0.0.1", port);
            return client;
        }

        private void PumpUntil(Func<bool> condition, int timeoutMs = 10000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Timed out waiting for condition");
                foreach (Action poll in _pollers.ToList()) poll();
                Thread.Sleep(1);
            }
        }

        private static byte[] RandomBytes(int size)
        {
            var bytes = new byte[size];
            new Random(1).NextBytes(bytes);
            return bytes;
        }

        [Fact]
        public void Client_receives_world_and_joins()
        {
            var world = new FakeWorld { Bytes = RandomBytes(4 * 1024 * 1024 + 123) };
            var (server, port) = StartServer(world);
            RemotePlayer joined = null;
            server.PlayerJoined += p => joined = p;

            ClientSession client = Connect(port, "alice");
            byte[] received = null;
            client.WorldReceived += (bytes, id) =>
            {
                received = bytes;
                client.ReportLoaded();
            };

            PumpUntil(() => joined != null);

            Assert.Equal(world.Bytes, received);
            Assert.Equal(ClientState.InGame, client.State);
            Assert.Equal(1, client.Slot);
            Assert.Equal("Test session", client.SessionName);
            Assert.Equal("alice", joined.PlayerId);
            Assert.Equal(RemotePlayerState.InGame, joined.State);
        }

        [Fact]
        public void Returning_player_gets_their_hero_without_character_creation()
        {
            var directory = new FakeDirectory();
            directory.Heroes["alice"] = "lord_alice";
            var (_, port) = StartServer(new FakeWorld { Bytes = new byte[100] }, directory: directory);

            ClientSession client = Connect(port, "alice");
            bool askedForCharacter = false;
            client.StateChanged += s => askedForCharacter |= s == ClientState.CreatingCharacter;
            client.WorldReceived += (b, id) => client.ReportLoaded();
            PumpUntil(() => client.State == ClientState.InGame);

            Assert.False(askedForCharacter);
            Assert.Equal("lord_alice", client.HeroId);
            Assert.Empty(directory.Created);
        }

        [Fact]
        public void New_player_creates_character_then_receives_world_with_new_hero()
        {
            var directory = new FakeDirectory { KnowEveryone = false };
            var (server, port) = StartServer(new FakeWorld { Bytes = new byte[100] }, directory: directory);

            ClientSession client = Connect(port, "newbie");
            client.StateChanged += s =>
            {
                if (s == ClientState.CreatingCharacter) client.SubmitCharacter(ValidSpec());
            };
            client.WorldReceived += (b, id) => client.ReportLoaded();
            PumpUntil(() => server.Players.Any(p => p.State == RemotePlayerState.InGame));

            Assert.Equal("new_hero_newbie", client.HeroId);
            Assert.Equal("Aldric", Assert.Single(directory.Created).Name);
            Assert.Equal("new_hero_newbie", server.Players.Single().HeroId);
        }

        [Fact]
        public void Invalid_character_is_rejected()
        {
            var (_, port) = StartServer(new FakeWorld { Bytes = new byte[10] }, directory: new FakeDirectory { KnowEveryone = false });
            ClientSession client = Connect(port, "p1");
            client.StateChanged += s =>
            {
                if (s == ClientState.CreatingCharacter) client.SubmitCharacter(new CharacterSpec { Name = "", ClanName = "x", CultureId = "vlandia" });
            };

            PumpUntil(() => client.State == ClientState.Rejected);

            Assert.Equal(RejectReason.CharacterInvalid, client.RejectInfo.Reason);
        }

        [Fact]
        public void Character_refused_by_host_is_rejected_with_reason()
        {
            var directory = new FakeDirectory { KnowEveryone = false, RefuseWith = "unknown culture 'atlantis'" };
            var (_, port) = StartServer(new FakeWorld { Bytes = new byte[10] }, directory: directory);
            ClientSession client = Connect(port, "p1");
            client.StateChanged += s =>
            {
                if (s == ClientState.CreatingCharacter) client.SubmitCharacter(ValidSpec());
            };

            PumpUntil(() => client.State == ClientState.Rejected);

            Assert.Equal(RejectReason.CharacterInvalid, client.RejectInfo.Reason);
            Assert.Contains("atlantis", client.RejectInfo.Details);
        }

        [Fact]
        public void Hero_created_during_a_capture_waits_for_the_next_capture()
        {
            var world = new FakeWorld { Bytes = new byte[100], Manual = true };
            var directory = new FakeDirectory();
            directory.Heroes["old"] = "hero_old";
            directory.KnowEveryone = false;
            var (_, port) = StartServer(world, directory: directory);

            // A returning player starts capture #1, which stays in flight.
            ClientSession returning = Connect(port, "old");
            PumpUntil(() => world.PendingCount == 1);

            // A new player's hero is created while capture #1 is still running.
            ClientSession newcomer = Connect(port, "new");
            newcomer.StateChanged += s =>
            {
                if (s == ClientState.CreatingCharacter) newcomer.SubmitCharacter(ValidSpec());
            };
            PumpUntil(() => directory.Created.Count == 1);
            Assert.Equal(1, world.Captures);

            // Capture #1 serves only the returning player and triggers capture #2 for the newcomer.
            byte[] returningWorld = null, newcomerWorld = null;
            returning.WorldReceived += (b, id) => returningWorld = b;
            newcomer.WorldReceived += (b, id) => newcomerWorld = b;
            world.CompleteNext();
            PumpUntil(() => returningWorld != null && world.PendingCount == 1);
            Assert.Null(newcomerWorld);
            Assert.Equal(2, world.Captures);

            world.CompleteNext();
            PumpUntil(() => newcomerWorld != null);
            Assert.Equal("new_hero_new", newcomer.HeroId);
        }

        [Fact]
        public void Compressible_world_round_trips()
        {
            // Campaign saves are highly compressible; random bytes above are not.
            var bytes = new byte[3 * 1024 * 1024];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 7 == 0 ? i : 0);
            var (_, port) = StartServer(new FakeWorld { Bytes = bytes });

            ClientSession client = Connect(port, "dave");
            byte[] received = null;
            client.WorldReceived += (b, id) => received = b;
            PumpUntil(() => received != null);

            Assert.Equal(bytes, received);
        }

        [Fact]
        public void Mod_version_mismatch_is_rejected()
        {
            var (_, port) = StartServer(new FakeWorld { Bytes = new byte[10] });
            ClientSession client = Connect(port, "bob", Version(mod: "v0.0.9"));

            PumpUntil(() => client.State == ClientState.Rejected);

            Assert.Equal(RejectReason.ModVersionMismatch, client.RejectInfo.Reason);
        }

        [Fact]
        public void Module_mismatch_is_rejected_with_details()
        {
            var (_, port) = StartServer(new FakeWorld { Bytes = new byte[10] });
            var version = Version("v0.1.0", "Native v1.4.8", "SandBox v1.4.8", "MbMultiplayer v0.1.0", "SomeMod v2");
            ClientSession client = Connect(port, "carol", version);

            PumpUntil(() => client.State == ClientState.Rejected);

            Assert.Equal(RejectReason.ModuleMismatch, client.RejectInfo.Reason);
            Assert.Contains("SomeMod v2", client.RejectInfo.Details);
        }

        [Fact]
        public void Session_full_is_rejected()
        {
            var (server, port) = StartServer(new FakeWorld { Bytes = new byte[10] }, maxRemote: 1);
            ClientSession first = Connect(port, "p1");
            first.WorldReceived += (b, id) => first.ReportLoaded();
            PumpUntil(() => first.State == ClientState.InGame);

            ClientSession second = Connect(port, "p2");
            PumpUntil(() => second.State == ClientState.Rejected);

            Assert.Equal(RejectReason.SessionFull, second.RejectInfo.Reason);
            Assert.Single(server.Players);
        }

        [Fact]
        public void Duplicate_player_is_rejected()
        {
            var (_, port) = StartServer(new FakeWorld { Bytes = new byte[10] });
            ClientSession first = Connect(port, "same");
            first.WorldReceived += (b, id) => first.ReportLoaded();
            PumpUntil(() => first.State == ClientState.InGame);

            ClientSession second = Connect(port, "same");
            PumpUntil(() => second.State == ClientState.Rejected);

            Assert.Equal(RejectReason.DuplicatePlayer, second.RejectInfo.Reason);
        }

        [Fact]
        public void Client_with_the_hosts_player_id_is_rejected()
        {
            var (server, port) = StartServer(new FakeWorld { Bytes = new byte[10] });
            server.HostPlayerId = "host-machine";
            ClientSession client = Connect(port, "host-machine");

            PumpUntil(() => client.State == ClientState.Rejected);

            Assert.Equal(RejectReason.DuplicatePlayer, client.RejectInfo.Reason);
        }

        [Fact]
        public void Players_joining_together_share_one_world_capture()
        {
            var world = new FakeWorld { Bytes = RandomBytes(200_000) };
            var (server, port) = StartServer(world);
            var clients = Enumerable.Range(0, 3).Select(i => Connect(port, "p" + i)).ToList();
            foreach (ClientSession c in clients) c.WorldReceived += (b, id) => c.ReportLoaded();

            PumpUntil(() => clients.All(c => c.State == ClientState.InGame));

            Assert.Equal(new[] { 1, 2, 3 }, clients.Select(c => c.Slot).OrderBy(s => s));
            Assert.InRange(world.Captures, 1, 3);
        }

        [Fact]
        public void Slot_is_freed_when_player_leaves()
        {
            var (server, port) = StartServer(new FakeWorld { Bytes = new byte[10] }, maxRemote: 1);
            string leftReason = null;
            server.PlayerLeft += (p, reason) => leftReason = reason;

            ClientSession first = Connect(port, "p1");
            first.WorldReceived += (b, id) => first.ReportLoaded();
            // Wait for the server's view: the client marks itself InGame before ClientReady arrives.
            PumpUntil(() => server.Players.Any(p => p.State == RemotePlayerState.InGame));
            first.Disconnect();
            PumpUntil(() => leftReason != null);

            ClientSession second = Connect(port, "p2");
            second.WorldReceived += (b, id) => second.ReportLoaded();
            PumpUntil(() => second.State == ClientState.InGame);
            Assert.Equal(1, second.Slot);
        }

        [Fact]
        public void Failed_world_capture_rejects_waiting_player()
        {
            var (_, port) = StartServer(new FakeWorld { Bytes = null });
            ClientSession client = Connect(port, "p1");

            PumpUntil(() => client.State == ClientState.Rejected);

            Assert.Equal(RejectReason.WorldUnavailable, client.RejectInfo.Reason);
        }

        public void Dispose()
        {
            foreach (IDisposable d in _disposables) d.Dispose();
        }
    }
}

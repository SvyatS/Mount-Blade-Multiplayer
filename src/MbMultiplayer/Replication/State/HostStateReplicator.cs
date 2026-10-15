using MbMultiplayer.Core.Replication;
using MbMultiplayer.Core.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Host side of the general state channel (D8): finds changed saveable state with
    /// <see cref="MasterTracker"/> and sends it to every client in its own numbering.
    ///
    /// A client's numbering is the world graph at the capture it received. Changes made while the
    /// client is still loading are queued and delivered right after it enters the game.
    /// </summary>
    internal sealed class HostStateReplicator
    {
        private static readonly TimeSpan SweepBudget = TimeSpan.FromMilliseconds(3);
        private const double StatsInterval = 10.0;

        private sealed class Peer
        {
            public ClientSpace Space;
            public bool Live;
            public uint Sequence;
            public readonly Queue<StateBatch> Queued = new Queue<StateBatch>();
            public long BytesSent, Batches;
        }

        private readonly ServerSession _server;
        private readonly MasterTracker _master = new MasterTracker();
        private readonly Dictionary<RemotePlayer, Peer> _peers = new Dictionary<RemotePlayer, Peer>();
        private readonly Dictionary<string, int> _changesByMember = new Dictionary<string, int>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _nextStats = StatsInterval;
        private WorldGraph _lastCapture;
        private long _changedObjects, _changedContainers;

        public HostStateReplicator(ServerSession server)
        {
            _server = server;
        }

        /// <summary>
        /// Before capturing the world for joining players: deliver every pending change to the
        /// existing clients, so the snapshot and the baselines agree.
        /// </summary>
        public void BeforeCapture()
        {
            if (_master.ObjectCount == 0) return;
            var sw = Stopwatch.StartNew();
            _master.SweepAll(OnObjectChanged, OnContainerChanged);
            FlushVolatile(force: true);
            Flush();
            _master.SettleNewObjects();
            ModLog.Info($"[State] Full sweep before capture: {sw.ElapsedMilliseconds} ms");
        }

        /// <summary>Right after the capture, in the same frame: this graph is what joining players receive.</summary>
        public void OnCaptured(WorldGraph graph)
        {
            _lastCapture = graph;
            var sw = Stopwatch.StartNew();
            _master.AddGraph(graph);
            ModLog.Info($"[State] Master now tracks {_master.ObjectCount} objects, {_master.ContainerCount} containers " +
                        $"(+{sw.ElapsedMilliseconds} ms)");
        }

        /// <summary>The player was sent the last captured world; start recording changes for them.</summary>
        public void OnWorldSent(RemotePlayer player)
        {
            if (_lastCapture == null) return;
            _peers[player] = new Peer { Space = new ClientSpace(_lastCapture) };
        }

        public void OnPlayerJoined(RemotePlayer player)
        {
            if (!_peers.TryGetValue(player, out Peer peer)) return;
            peer.Live = true;
            int queued = peer.Queued.Count;
            while (peer.Queued.Count > 0) Send(player, peer, peer.Queued.Dequeue());
            ModLog.Info($"[State] {player.Name} is live; delivered {queued} queued batch(es)");
        }

        public void OnPlayerLeft(RemotePlayer player) => _peers.Remove(player);

        public void Tick()
        {
            if (_peers.Count == 0 || _master.ObjectCount == 0) return;

            _master.Sweep(SweepBudget, OnObjectChanged, OnContainerChanged);
            double now = _clock.Elapsed.TotalSeconds;
            if (now >= _nextFlush)
            {
                _nextFlush = now + FlushInterval;
                FlushVolatile(force: false);
                Flush();
            }
            // Baselines of newly referenced objects are taken in the same frame they were encoded.
            _master.SettleNewObjects();

            if (_clock.Elapsed.TotalSeconds >= _nextStats)
            {
                _nextStats = _clock.Elapsed.TotalSeconds + StatsInterval;
                LogStats();
            }
        }

        private void OnObjectChanged(object obj, List<int> members)
        {
            _changedObjects++;
            ClassInfo info = ClassInfo.For(obj.GetType());
            _immediate.Clear();
            foreach (int m in members)
            {
                string name = info.Members[m].Name;
                _changesByMember.TryGetValue(name, out int n);
                _changesByMember[name] = n + 1;

                if (info.Volatile[m])
                {
                    // Deferred: the latest value is sent when the object's volatile interval is up.
                    if (!_volatilePending.TryGetValue(obj, out VolatileEntry entry))
                    {
                        entry = new VolatileEntry { Due = _clock.Elapsed.TotalSeconds + ReplicationExclusions.VolatileInterval };
                        _volatilePending.Add(obj, entry);
                    }
                    entry.Members.Add(m);
                }
                else
                {
                    _immediate.Add(m);
                }
            }

            if (_immediate.Count > 0) WriteToPeers(obj, _immediate);
        }

        private void WriteToPeers(object obj, IEnumerable<int> members)
        {
            foreach (Peer peer in _peers.Values)
            {
                // Objects a client does not know reach it through the references that point to them.
                if (peer.Space.Knows(obj)) peer.Space.WriteMembers(obj, members);
            }
        }

        private sealed class VolatileEntry
        {
            public double Due;
            public readonly HashSet<int> Members = new HashSet<int>();
        }

        private readonly Dictionary<object, VolatileEntry> _volatilePending = new Dictionary<object, VolatileEntry>(ReferenceComparer.Instance);
        private readonly List<int> _immediate = new List<int>();
        private readonly List<object> _due = new List<object>();
        private const double FlushInterval = 0.2;
        private double _nextFlush;

        private void FlushVolatile(bool force)
        {
            double now = _clock.Elapsed.TotalSeconds;
            _due.Clear();
            foreach (KeyValuePair<object, VolatileEntry> pair in _volatilePending)
            {
                if (force || pair.Value.Due <= now) _due.Add(pair.Key);
            }
            foreach (object obj in _due)
            {
                WriteToPeers(obj, _volatilePending[obj].Members);
                _volatilePending.Remove(obj);
            }
        }

        private void OnContainerChanged(object container)
        {
            _changedContainers++;
            foreach (Peer peer in _peers.Values)
            {
                if (peer.Space.KnowsContainer(container)) peer.Space.WriteContainer(container);
            }
        }

        private void Flush()
        {
            foreach (KeyValuePair<RemotePlayer, Peer> pair in _peers)
            {
                Peer peer = pair.Value;
                byte[] payload = peer.Space.TakeBatch();
                if (payload == null) continue;

                StateBatch batch = StateBatch.Create(++peer.Sequence, payload);
                if (peer.Live) Send(pair.Key, peer, batch);
                else peer.Queued.Enqueue(batch);
            }
        }

        private void Send(RemotePlayer player, Peer peer, StateBatch batch)
        {
            peer.BytesSent += _server.SendCounted(player, batch, Core.Transport.Delivery.ReliableOrdered);
            peer.Batches++;
        }

        private void LogStats()
        {
            double seconds = _clock.Elapsed.TotalSeconds;
            foreach (KeyValuePair<RemotePlayer, Peer> pair in _peers)
            {
                Peer p = pair.Value;
                ModLog.Info($"[State] -> {pair.Key.Name}: {p.Batches} batches, {p.BytesSent / 1024.0:F1} KB ({p.BytesSent / seconds / 1024.0:F2} KB/s), " +
                            $"created {p.Space.ObjectsCreated} objects / {p.Space.ContainersCreated} containers");
            }
            string top = string.Join(", ", _changesByMember.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key}={kv.Value}"));
            ModLog.Info($"[State] sweeps {_master.Sweeps}, tracked {_master.ObjectCount}/{_master.ContainerCount}, " +
                        $"changed objects {_changedObjects}, containers {_changedContainers}; top members: {top}");
        }
    }
}

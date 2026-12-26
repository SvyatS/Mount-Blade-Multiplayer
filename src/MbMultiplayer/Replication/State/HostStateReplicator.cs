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
            public int CheckObjectCursor, CheckContainerCursor;
            public readonly BehaviorCheck BehaviorChecks = new BehaviorCheck();
        }

        private const double CheckInterval = 1.0;
        private const int CheckBlocksPerKind = 40;
        private double _nextCheck = 5.0;

        /// <summary>
        /// Desync check: right after a flush (the client applies these batches first), hash blocks of
        /// the client's objects and containers whose state has been completely sent.
        /// </summary>
        private void SendChecks()
        {
            foreach (KeyValuePair<RemotePlayer, Peer> pair in _peers)
            {
                Peer peer = pair.Value;
                if (!peer.Live) continue;
                Send(pair.Key, peer, BuildCheck(peer, containers: false));
                Send(pair.Key, peer, BuildCheck(peer, containers: true));
            }
        }

        /// <summary>Diagnostics: per-member detail of a block the client found mismatched.</summary>
        public void OnDetailRequest(RemotePlayer player, CheckDetailRequest request)
        {
            if (!_peers.TryGetValue(player, out Peer peer)) return;
            ClientSpace space = peer.Space;
            var detail = new CheckDetail { Containers = request.Containers };
            string path = RosterTrace.Swap("repair");
            for (int i = 0; i < StateCheck.BlockSize; i++)
            {
                if ((request.Mask & (1u << i)) == 0) continue;
                int id = (int)request.Start + i;
                var item = new CheckDetail.Item { Id = (uint)id };
                if (request.Containers && id < space.ContainerCount)
                {
                    object c = space.ContainerAt(id);
                    item.Clean = _master.IsContainerClean(c);
                    RosterTrace.Dump(c, _master);
                    StateHash.ContainerDetail(c, space, out item.Hashes, out item.Previews);
                    // Self-repair: the client diverged from fully-sent state (something on the client
                    // changed it locally). Send the host's state again; it overwrites the local change.
                    if (item.Clean) space.WriteContainer(c, whole: true);
                }
                else if (!request.Containers && id < space.ObjectCount)
                {
                    object o = space.ObjectAt(id);
                    item.Clean = _master.IsObjectClean(o);
                    RosterTrace.Dump(o, _master);
                    StateHash.ObjectDetail(o, space, out item.Hashes, out item.Previews, out _);
                    if (item.Clean) space.WriteMembers(o, AllMembers(o));
                }
                detail.Items.Add(item);
            }
            RosterTrace.Path = path;
            Repairs++;
            Send(player, peer, detail);
        }

        public long Repairs { get; private set; }

        /// <summary>The client found a behavior's records different: send all of them again.</summary>
        public void OnBehaviorRepairRequest(RemotePlayer player, BehaviorRepairRequest request)
        {
            if (!_peers.TryGetValue(player, out Peer peer)) return;
            HostBehaviorTracker.Tracked t = _behaviors.Find(request.BehaviorId);
            if (t == null) return;
            peer.Space.WriteBehavior(t.Id, _behaviors.Records(t), repair: true);
            BehaviorRepairs++;
            ModLog.Info($"[Behaviors] {player.Name}: {t.Id} differs; sent its {t.Values.Count} records again");
        }

        public long BehaviorRepairs { get; private set; }

        private static IEnumerable<int> AllMembers(object obj)
        {
            ClassInfo info = ClassInfo.For(obj.GetType());
            for (int i = 0; i < info.Members.Length; i++)
            {
                if (info.IsSwept(i)) yield return i;
            }
        }

        private StateCheck BuildCheck(Peer peer, bool containers)
        {
            ClientSpace space = peer.Space;
            IRefHasher refs = space;
            int count = containers ? space.ContainerCount : space.ObjectCount;
            ref int cursor = ref (containers ? ref peer.CheckContainerCursor : ref peer.CheckObjectCursor);
            var check = new StateCheck { Containers = containers };

            for (int b = 0; b < CheckBlocksPerKind && count > 0; b++)
            {
                if (cursor >= count) cursor = 0;
                var block = new StateCheck.Block { Start = (uint)cursor, Hash = Fnv.Offset };
                for (int i = 0; i < StateCheck.BlockSize && cursor + i < count; i++)
                {
                    object item = containers ? space.ContainerAt(cursor + i) : space.ObjectAt(cursor + i);
                    bool clean = containers ? _master.IsContainerClean(item) : _master.IsObjectClean(item);
                    if (!clean) continue;
                    ulong h = containers ? StateHash.Container(item, refs) : StateHash.Object(item, refs);
                    block.Hash = StateHash.Combine(block.Hash, h);
                    block.Mask |= 1u << i;
                }
                cursor += StateCheck.BlockSize;
                if (block.Mask != 0) check.Blocks.Add(block);
            }
            return check;
        }

        private readonly ServerSession _server;
        private readonly MasterTracker _master = new MasterTracker();
        private readonly HostBehaviorTracker _behaviors;

        /// <summary>MBMP_NO_BEHAVIORS=1: diagnostics switch, campaign behavior state is not replicated.</summary>
        private static readonly bool NoBehaviors = Environment.GetEnvironmentVariable("MBMP_NO_BEHAVIORS") == "1";
        private readonly Dictionary<RemotePlayer, Peer> _peers = new Dictionary<RemotePlayer, Peer>();
        private readonly Dictionary<string, int> _changesByMember = new Dictionary<string, int>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _nextStats = StatsInterval;
        private WorldGraph _lastCapture;
        private long _changedObjects, _changedContainers;
        private readonly TrafficStats _traffic = new TrafficStats();
        private const double TrafficInterval = 60.0;
        private double _trafficSince;

        public HostStateReplicator(ServerSession server)
        {
            _server = server;
            _behaviors = new HostBehaviorTracker(_master);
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
            _behaviors.UpdateAll(OnBehaviorChanged);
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
            // Campaign behaviors' state lives outside the graph; its baseline is taken at the first capture.
            if (!_behaviors.Started && !NoBehaviors && TaleWorlds.CampaignSystem.Campaign.Current != null)
            {
                _behaviors.Start(TaleWorlds.CampaignSystem.Campaign.Current, _clock.Elapsed.TotalSeconds);
                _master.SettleNewObjects();
            }
            ModLog.Info($"[State] Master now tracks {_master.ObjectCount} objects, {_master.ContainerCount} containers " +
                        $"(+{sw.ElapsedMilliseconds} ms)");
        }

        /// <summary>The player was sent the last captured world; start recording changes for them.</summary>
        public void OnWorldSent(RemotePlayer player)
        {
            if (_lastCapture == null) return;
            var peer = new Peer { Space = new ClientSpace(_lastCapture, _traffic, _master.OwnerType) };
            _peers[player] = peer;
            // The world it loaded has the behaviors' state as of the save; replace all of it with the
            // host's live state (behavior-only objects are not in the graph, so they are created anew).
            int records = 0;
            foreach (HostBehaviorTracker.Tracked t in _behaviors.All)
            {
                if (t.Failed || t.Values.Count == 0) continue;
                peer.Space.WriteBehavior(t.Id, _behaviors.Records(t), repair: false);
                records += t.Values.Count;
            }
            ModLog.Info($"[Behaviors] {player.Name}: {records} records of {_behaviors.Count} behaviors queued");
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

        /// <summary>
        /// A command changed these objects: send their changes with the next batch instead of when the
        /// sweep reaches them. Must run before this frame's <see cref="Tick"/> (it settles new objects).
        /// </summary>
        public void Touch(IEnumerable<object> objects)
        {
            if (_peers.Count == 0 || _master.ObjectCount == 0) return;
            string path = RosterTrace.Swap("touch");
            foreach (object obj in objects) _master.CheckNow(obj, OnObjectChanged, OnContainerChanged);
            RosterTrace.Path = path;
        }

        public void Tick()
        {
            if (_peers.Count == 0 || _master.ObjectCount == 0) return;

            RosterTrace.Frame++;
            RosterTrace.Path = "sweep";
            _master.Sweep(SweepBudget, OnObjectChanged, OnContainerChanged);
            double now = _clock.Elapsed.TotalSeconds;
            RosterTrace.Path = "behavior";
            _behaviors.Tick(now, OnBehaviorChanged);
            RosterTrace.Path = "flush";
            if (now >= _nextFlush)
            {
                _nextFlush = now + FlushInterval;
                FlushVolatile(force: false);
                Flush();
                SendBehaviorChecks();
                if (now >= _nextCheck)
                {
                    _nextCheck = now + CheckInterval;
                    SendChecks();
                }
            }
            // Objects and containers first referenced this frame get their contents written now, in the
            // same state their baselines are taken in. Writing them only when the batch is sent (up to
            // 200 ms later) could pair a roster's older count with its newer element array.
            foreach (Peer peer in _peers.Values) peer.Space.FlushPending();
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

        /// <summary>
        /// Changed records go to every client; a check entry (hash of the records as just sent, in the
        /// client's numbering) goes with the next flush, after the batch that carries them.
        /// </summary>
        private void OnBehaviorChanged(HostBehaviorTracker.Tracked t, List<KeyValuePair<string, object>> changed, bool check)
        {
            foreach (Peer peer in _peers.Values)
            {
                if (changed.Count > 0)
                {
                    int before = peer.Space.PendingLength;
                    peer.Space.WriteBehavior(t.Id, changed, repair: false);
                    peer.Space.FlushPending(); // new nested objects now, to count them with the records
                    t.Bytes += peer.Space.PendingLength - before;
                }
                if (check && peer.Live) peer.BehaviorChecks.Entries.Add(new BehaviorCheck.Entry { BehaviorId = t.Id, Hash = HostBehaviorTracker.Hash(t, peer.Space) });
            }
            _behaviorRecordsSent += changed.Count;
        }

        private long _behaviorRecordsSent;

        private void SendBehaviorChecks()
        {
            foreach (KeyValuePair<RemotePlayer, Peer> pair in _peers)
            {
                BehaviorCheck check = pair.Value.BehaviorChecks;
                if (check.Entries.Count == 0) continue;
                if (pair.Value.Live) Send(pair.Key, pair.Value, check);
                pair.Value.BehaviorChecks.Entries.Clear();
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

        private void Send(RemotePlayer player, Peer peer, Core.Protocol.IMessage message)
        {
            peer.BytesSent += _server.SendCounted(player, message, Core.Transport.Delivery.ReliableOrdered);
            if (message is StateBatch) peer.Batches++;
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
            if (seconds - _trafficSince >= TrafficInterval)
            {
                ModLog.Info($"[Traffic] {_traffic.TakeTop(15, seconds - _trafficSince)}");
                _trafficSince = seconds;
            }
            string top = string.Join(", ", _changesByMember.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key}={kv.Value}"));
            ModLog.Info($"[State] sweeps {_master.Sweeps}, tracked {_master.ObjectCount}/{_master.ContainerCount}, " +
                        $"changed objects {_changedObjects}, containers {_changedContainers}; top members: {top}");
            ModLog.Info($"[Behaviors] {_behaviors.Describe(8)}; records sent {_behaviorRecordsSent}, repairs {BehaviorRepairs}");
        }
    }
}

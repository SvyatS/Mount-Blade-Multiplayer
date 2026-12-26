using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Host side, per client: the client's object numbering (its world graph at join time plus
    /// everything created for it since) and the batch being built this frame.
    ///
    /// Encoding a reference to an object the client does not know yet registers it, emits a create
    /// operation (into a separate buffer that precedes all member data in the batch) and queues its
    /// full contents, so the client can always resolve every reference in a batch.
    /// </summary>
    internal sealed class ClientSpace : IRefEncoder, IRefHasher
    {
        private readonly List<object> _objectsById = new List<object>(65536);
        private readonly List<object> _containersById = new List<object>(65536);

        public int ObjectCount => _objectsById.Count;
        public int ContainerCount => _containersById.Count;
        public object ObjectAt(int id) => _objectsById[id];
        public object ContainerAt(int id) => _containersById[id];

        // IRefHasher in the client's numbering, without registering anything (desync check).
        ulong IRefHasher.ObjectKey(object obj) => _objectIds.TryGetValue(obj, out int id) ? (ulong)id : StateHash.UnknownReference;
        ulong IRefHasher.ContainerKey(object container) =>
            _containerIds.TryGetValue(container, out int id) ? (ulong)id : StateHash.UnknownReference;

        // Default comparers on purpose: the client's numbering came from the save system's walk,
        // which uses them (WorldGraph mirrors it).
        private readonly Dictionary<object, int> _objectIds = new Dictionary<object, int>(65536);
        private readonly Dictionary<object, int> _containerIds = new Dictionary<object, int>(65536);
        private int _nextObjectId, _nextContainerId;

        private readonly NetDataWriter _creates = new NetDataWriter(true, 4096);
        private readonly NetDataWriter _sets = new NetDataWriter(true, 16384);
        private readonly NetWriterAdapter _createsAdapter, _setsAdapter;
        private readonly Queue<object> _pendingObjects = new Queue<object>();
        private readonly Queue<object> _pendingContainers = new Queue<object>();
        private readonly List<int> _allMembers = new List<int>();

        public int ObjectsCreated { get; private set; }
        public int ContainersCreated { get; private set; }

        private readonly TrafficStats _traffic;
        private readonly System.Func<object, System.Type> _ownerType;

        public ClientSpace(WorldGraph graph, TrafficStats traffic, System.Func<object, System.Type> containerOwnerType)
        {
            _traffic = traffic;
            _ownerType = containerOwnerType;
            foreach (object o in graph.Objects)
            {
                _objectIds[o] = _nextObjectId++;
                _objectsById.Add(o);
            }
            foreach (object c in graph.Containers)
            {
                _containerIds[c] = _nextContainerId++;
                _containersById.Add(c);
            }
            _createsAdapter = new NetWriterAdapter(_creates);
            _setsAdapter = new NetWriterAdapter(_sets);
        }

        /// <summary>Bytes written for the batch being built (statistics).</summary>
        public int PendingLength => _creates.Length + _sets.Length;

        public bool Knows(object obj) => _objectIds.ContainsKey(obj);

        public bool KnowsContainer(object container) => _containerIds.ContainsKey(container);

        public int ObjectId(object obj)
        {
            if (_objectIds.TryGetValue(obj, out int id)) return id;

            id = _nextObjectId++;
            _objectIds.Add(obj, id);
            _objectsById.Add(obj);
            ObjectsCreated++;
            _creates.Put(StateOps.CreateObject);
            _creates.PutVarUInt((uint)id);
            ClassInfo.For(obj.GetType()).Definition.SaveId.WriteTo(_createsAdapter);
            if (obj is TaleWorlds.ObjectSystem.MBObjectBase mb)
            {
                _creates.Put(mb.StringId ?? "");
                _creates.Put(mb.Id.InternalValue);
            }
            _pendingObjects.Enqueue(obj);
            return id;
        }

        public int ContainerId(object container)
        {
            if (_containerIds.TryGetValue(container, out int id)) return id;

            id = _nextContainerId++;
            _containerIds.Add(container, id);
            _containersById.Add(container);
            ContainersCreated++;
            ContainerInfo info = ContainerInfo.For(container.GetType());
            _creates.Put(StateOps.CreateContainer);
            _creates.PutVarUInt((uint)id);
            info.Definition.SaveId.WriteTo(_createsAdapter);
            _creates.PutVarUInt((uint)(container is System.Array a ? a.Length : 0));
            _pendingContainers.Enqueue(container);
            return id;
        }

        /// <summary>Writes the given members; local-only members are always skipped.</summary>
        public void WriteMembers(object obj, IEnumerable<int> memberIndices)
        {
            ClassInfo info = ClassInfo.For(obj.GetType());
            if (info.IsWholeTypeExcluded) return;
            int id = ObjectId(obj);
            RosterTrace.OnWriteObject(obj, id);

            _sets.Put(StateOps.SetMembers);
            _sets.PutVarUInt((uint)id);
            int countPosition = _sets.Length;
            _sets.Put((ushort)0); // patched below
            int written = 0;
            foreach (int index in memberIndices)
            {
                if (info.Excluded[index]) continue;
                _sets.PutVarUInt((uint)index);
                int before = _sets.Length;
                info.Members[index].Codec.Write(_sets, info.Members[index].Get(obj), this, _setsAdapter);
                written++;
                if (!_new) _traffic.Add(info.Members[index].Name, null, _sets.Length - before);
            }
            PatchUShort(_sets, countPosition, written);
            if (_new) _traffic.Add("new", obj.GetType(), _sets.Length - countPosition);
        }

        private struct Sent
        {
            public ulong Keys;
            public ulong[] Values;
        }

        /// <summary>What this client was last sent of a container, once it has changed.</summary>
        private readonly Dictionary<int, Sent> _sent = new Dictionary<int, Sent>();
        private readonly List<int> _changedElements = new List<int>();

        /// <summary>
        /// Writes a container: only the changed elements if the client's copy is known, all of it
        /// otherwise or with <paramref name="whole"/> (repairs: the client's copy is not what was sent).
        /// </summary>
        public void WriteContainer(object container, bool whole = false)
        {
            int id = ContainerId(container);
            RosterTrace.OnWriteContainer(container, id);
            ContainerInfo info = ContainerInfo.For(container.GetType());
            if (_new || !info.HasStableElements)
            {
                WriteWhole(container, id);
                return;
            }

            ulong[] values = info.ValueHashes(container, this, out ulong keys);
            bool partly = !whole && _sent.TryGetValue(id, out Sent sent) && sent.Keys == keys && sent.Values.Length == values.Length;
            if (partly)
            {
                _changedElements.Clear();
                ulong[] before = _sent[id].Values;
                for (int i = 0; i < values.Length; i++)
                {
                    // An object the client does not know yet has no hash of its own: always sent.
                    if (values[i] != before[i]) _changedElements.Add(i);
                }
                if (_changedElements.Count == 0) return;
                partly = _changedElements.Count * 2 <= values.Length;
            }
            if (partly)
            {
                _sets.Put(StateOps.SetElements);
                _sets.PutVarUInt((uint)id);
                int start = _sets.Length;
                info.WriteElements(_sets, container, _changedElements, this, _setsAdapter);
                _traffic.Add((object)_ownerType(container) ?? "?", container.GetType(), _sets.Length - start);
            }
            else
            {
                WriteWhole(container, id);
            }
            // Hashed again: writing has given numbers to objects that had none.
            values = info.ValueHashes(container, this, out keys);
            _sent[id] = new Sent { Keys = keys, Values = values };
        }

        private void WriteWhole(object container, int id)
        {
            _sets.Put(StateOps.SetContainer);
            _sets.PutVarUInt((uint)id);
            int before = _sets.Length;
            ContainerInfo.For(container.GetType()).Write(_sets, container, this, _setsAdapter);
            System.Type owner = _ownerType(container);
            _traffic.Add(_new ? "new container of" : (object)(owner ?? container.GetType()), _new ? owner ?? container.GetType() : container.GetType(), _sets.Length - before);
        }

        public const byte BehaviorRepairFlag = 1;

        private readonly List<object> _knownRecordContainers = new List<object>();

        /// <summary>
        /// Writes campaign behavior records (BehaviorRecords). A container record travels with its
        /// contents: a new one through its creation, a known one written again (its contents changed).
        /// </summary>
        public void WriteBehavior(string behaviorId, IReadOnlyCollection<KeyValuePair<string, object>> records, bool repair)
        {
            _knownRecordContainers.Clear();
            _sets.Put(StateOps.SetBehavior);
            _sets.Put(behaviorId);
            _sets.Put(repair ? BehaviorRepairFlag : (byte)0);
            _sets.PutVarUInt((uint)records.Count);
            foreach (KeyValuePair<string, object> record in records)
            {
                if (RecordCodec.IsContainer(record.Value) && KnowsContainer(record.Value)) _knownRecordContainers.Add(record.Value);
                _sets.Put(record.Key);
                RecordCodec.Write(_sets, record.Value, this, _setsAdapter);
            }
            foreach (object container in _knownRecordContainers) WriteContainer(container, whole: repair);
        }

        /// <summary>
        /// Writes the full contents of everything created for this client since the last call. The
        /// host calls it every frame, so contents match the state the master's baselines are taken in.
        /// </summary>
        public void FlushPending()
        {
            string path = RosterTrace.Swap("new");
            _new = true;
            FlushPendingInner();
            _new = false;
            RosterTrace.Path = path;
        }

        private bool _new;

        private void FlushPendingInner()
        {
            while (_pendingObjects.Count > 0 || _pendingContainers.Count > 0)
            {
                if (_pendingObjects.Count > 0)
                {
                    // A new object gets everything, including fast-channel members (e.g. its position).
                    object obj = _pendingObjects.Dequeue();
                    ClassInfo info = ClassInfo.For(obj.GetType());
                    _allMembers.Clear();
                    for (int i = 0; i < info.Members.Length; i++) _allMembers.Add(i);
                    WriteMembers(obj, _allMembers);
                }
                else
                {
                    WriteContainer(_pendingContainers.Dequeue());
                }
            }
        }

        /// <summary>The frame's batch (creates, then member/container data), or null if empty.</summary>
        public byte[] TakeBatch()
        {
            FlushPending();
            if (_creates.Length == 0 && _sets.Length == 0) return null;

            var batch = new byte[_creates.Length + _sets.Length + 1];
            System.Buffer.BlockCopy(_creates.Data, 0, batch, 0, _creates.Length);
            System.Buffer.BlockCopy(_sets.Data, 0, batch, _creates.Length, _sets.Length);
            batch[batch.Length - 1] = StateOps.End;
            _creates.Reset();
            _sets.Reset();
            return batch;
        }

        private static void PatchUShort(NetDataWriter writer, int position, int value)
        {
            writer.Data[position] = (byte)value;
            writer.Data[position + 1] = (byte)(value >> 8);
        }
    }
}

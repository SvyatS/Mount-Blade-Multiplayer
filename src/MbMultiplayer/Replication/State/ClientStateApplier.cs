using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Replication;
using System;
using System.Collections.Generic;
using TaleWorlds.SaveSystem.Definition;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Client side of the general state channel: the client's numbering is its world graph right
    /// after loading (identical to the host's capture, S5); batches create objects and set members
    /// and container contents in that numbering.
    /// </summary>
    internal sealed class ClientStateApplier : IRefDecoder
    {
        private readonly List<object> _objects;
        private readonly List<object> _containers;
        private uint _lastSequence;
        private long _batches, _ops, _bytes, _errors;

        public long ObjectsCreated { get; private set; }

        public ClientStateApplier(WorldGraph graph)
        {
            _objects = new List<object>(graph.Objects);
            _containers = new List<object>(graph.Containers);
            foreach (object obj in _objects) IndexRoster(obj);
        }

        public string Stats =>
            $"{_batches} batches, {_ops} ops, {_bytes / 1024.0:F1} KB, {ObjectsCreated} objects created, {PartiesRemoved} parties removed, {_errors} errors, " +
            $"space {_objects.Count}/{_containers.Count}";

        public void Apply(StateBatch batch)
        {
            if (batch.Sequence != _lastSequence + 1)
            {
                ModLog.Error($"[State] Batch sequence gap: expected {_lastSequence + 1}, got {batch.Sequence}");
            }
            _lastSequence = batch.Sequence;
            _batches++;

            byte[] payload = batch.GetPayload();
            _bytes += payload.Length;
            var reader = new NetDataReader(payload);
            var adapter = new NetReaderAdapter(reader);
            _createdThisBatch.Clear();
            var partiesBefore = new HashSet<TaleWorlds.CampaignSystem.Party.MobileParty>(TaleWorlds.CampaignSystem.Party.MobileParty.All);

            try
            {
                while (true)
                {
                    byte op = reader.GetByte();
                    if (op == StateOps.End) break;
                    _ops++;
                    Diagnostics.Watchdog.Step = $"state batch {batch.Sequence} op {op} at byte {reader.Position}";
                    switch (op)
                    {
                        case StateOps.CreateObject: CreateObject(reader, adapter); break;
                        case StateOps.CreateContainer: CreateContainer(reader, adapter); break;
                        case StateOps.SetMembers: SetMembers(reader, adapter); break;
                        case StateOps.SetContainer: SetContainer(reader, adapter); break;
                        default: throw new ProtocolException($"unknown state op {op}");
                    }
                }
            }
            catch (Exception ex)
            {
                // The rest of this batch cannot be parsed; the world may now differ from the host's.
                if (_errors++ < 20) ModLog.Error($"[State] Batch {batch.Sequence} failed after {_ops} ops", ex);
            }

            Diagnostics.Watchdog.Step = $"materialize {_createdThisBatch.Count} objects of batch {batch.Sequence}";
            Materializer.MaterializeNew(_createdThisBatch);
            Diagnostics.Watchdog.Step = $"refresh {_touchedThisBatch.Count} touched objects of batch {batch.Sequence}";
            foreach (object touched in _touchedThisBatch)
            {
                IndexRoster(touched); // its array may have been replaced
                Materializer.RefreshRoster(touched);
            }
            _touchedThisBatch.Clear();
            partiesBefore.ExceptWith(TaleWorlds.CampaignSystem.Party.MobileParty.All);
            if (partiesBefore.Count > 0)
            {
                PartiesRemoved += partiesBefore.Count;
                Materializer.RemoveDestroyed(partiesBefore);
            }
        }

        private readonly List<object> _createdThisBatch = new List<object>();
        private readonly HashSet<object> _touchedThisBatch = new HashSet<object>(ReferenceComparer.Instance);
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private double _nextRosterRefresh;

        public void Tick()
        {
        }

        // Roster element arrays are containers; a change to only the numbers in them never touches the
        // roster object, so map array → roster to refresh the right roster's caches.
        private static readonly System.Reflection.FieldInfo TroopRosterData =
            typeof(TaleWorlds.CampaignSystem.Roster.TroopRoster).GetField("data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo ItemRosterData =
            typeof(TaleWorlds.CampaignSystem.Roster.ItemRoster).GetField("_data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private readonly Dictionary<object, object> _rosterOfArray = new Dictionary<object, object>(ReferenceComparer.Instance);

        private void IndexRoster(object obj)
        {
            object array = obj is TaleWorlds.CampaignSystem.Roster.TroopRoster ? TroopRosterData.GetValue(obj)
                : obj is TaleWorlds.CampaignSystem.Roster.ItemRoster ? ItemRosterData.GetValue(obj) : null;
            if (array != null) _rosterOfArray[array] = obj;
        }

        public long PartiesRemoved { get; private set; }

        private static Type ReadType(NetReaderAdapter adapter)
        {
            SaveId saveId = SaveId.ReadSaveIdFrom(adapter);
            TypeDefinitionBase def = SaveSystemAccess.Definitions.TryGetTypeDefinition(saveId)
                                     ?? throw new ProtocolException("unknown type " + saveId.GetStringId());
            return def.Type;
        }

        private void CreateObject(NetDataReader r, NetReaderAdapter adapter)
        {
            int id = (int)r.GetVarUInt();
            Type type = ReadType(adapter);
            object created = ClassInfo.For(type).CreateUninitialized();
            Place(_objects, id, created);
            _createdThisBatch.Add(created);
            ObjectsCreated++;
        }

        private void CreateContainer(NetDataReader r, NetReaderAdapter adapter)
        {
            int id = (int)r.GetVarUInt();
            Type type = ReadType(adapter);
            int arrayLength = (int)r.GetVarUInt();
            Place(_containers, id, ContainerInfo.For(type).Create(arrayLength));
        }

        private void SetMembers(NetDataReader r, NetReaderAdapter adapter)
        {
            object target = Object((int)r.GetVarUInt());
            _touchedThisBatch.Add(target);
            int count = r.GetUShort();
            ClassInfo info = ClassInfo.For(target.GetType());
            for (int i = 0; i < count; i++)
            {
                int index = (int)r.GetVarUInt();
                MemberAccess member = info.Members[index];
                object value = member.Codec.Read(r, this, adapter);
                if (!info.Excluded[index]) member.Set(target, value);
            }
        }

        private void SetContainer(NetDataReader r, NetReaderAdapter adapter)
        {
            int id = (int)r.GetVarUInt();
            object container = Container(id);
            object result = ContainerInfo.For(container.GetType()).ReadInto(r, container, this, adapter);
            if (!ReferenceEquals(result, container)) _containers[id] = result;
            if (_rosterOfArray.TryGetValue(container, out object roster)) _touchedThisBatch.Add(roster);
        }

        public object Object(int id)
        {
            if (id < 0 || id >= _objects.Count || _objects[id] == null) throw new ProtocolException($"unknown object {id}");
            return _objects[id];
        }

        public object Container(int id)
        {
            if (id < 0 || id >= _containers.Count || _containers[id] == null) throw new ProtocolException($"unknown container {id}");
            return _containers[id];
        }

        private static void Place(List<object> list, int id, object value)
        {
            while (list.Count <= id) list.Add(null);
            list[id] = value;
        }
    }
}

using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Replication;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.SaveSystem.Definition;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Client side of the general state channel: the client's numbering is its world graph right
    /// after loading (identical to the host's capture, S5); batches create objects and set members
    /// and container contents in that numbering.
    /// </summary>
    internal sealed class ClientStateApplier : IRefDecoder, IRefHasher
    {
        private readonly List<object> _objects;
        private readonly List<object> _containers;
        private readonly Dictionary<object, int> _objectIds = new Dictionary<object, int>(65536, ReferenceComparer.Instance);
        private readonly Dictionary<object, int> _containerIds = new Dictionary<object, int>(65536, ReferenceComparer.Instance);
        private long _checkedBlocks, _mismatchedBlocks, _checkedItems;

        ulong IRefHasher.ObjectKey(object obj) => _objectIds.TryGetValue(obj, out int id) ? (ulong)id : StateHash.UnknownReference;
        ulong IRefHasher.ContainerKey(object container) =>
            _containerIds.TryGetValue(container, out int id) ? (ulong)id : StateHash.UnknownReference;

        /// <summary>Compares the host's block hashes with the same hashes over the local world.</summary>
        public void Check(StateCheck check)
        {
            List<object> items = check.Containers ? _containers : _objects;
            int requestsThisCheck = 0;
            foreach (StateCheck.Block block in check.Blocks)
            {
                _checkedBlocks++;
                ulong hash = Fnv.Offset;
                var types = new List<string>();
                for (int i = 0; i < StateCheck.BlockSize; i++)
                {
                    if ((block.Mask & (1u << i)) == 0) continue;
                    _checkedItems++;
                    int id = (int)block.Start + i;
                    object item = id < items.Count ? items[id] : null;
                    ulong h = item == null ? StateHash.UnknownReference
                        : check.Containers ? StateHash.Container(item, this) : StateHash.Object(item, this);
                    hash = StateHash.Combine(hash, h);
                    types.Add(item?.GetType().Name ?? "<missing>");
                }
                if (hash != block.Hash)
                {
                    _mismatchedBlocks++;
                    if (_mismatchedBlocks <= 30)
                    {
                        ModLog.Error($"[Check] DESYNC in {(check.Containers ? "containers" : "objects")} {block.Start}..{block.Start + StateCheck.BlockSize - 1}: " +
                                     string.Join(", ", types.GroupBy(t => t).Select(g => $"{g.Key}×{g.Count()}")));
                    }
                    // Every mismatch is reported: the host answers with detail and re-sends the state.
                    if (requestsThisCheck++ < MaxDetailRequestsPerCheck && SendToHost != null)
                    {
                        _detailRequests++;
                        SendToHost(new CheckDetailRequest { Containers = check.Containers, Start = block.Start, Mask = block.Mask });
                    }
                }
            }
        }

        public string CheckStats => $"checked {_checkedBlocks} blocks / {_checkedItems} items, mismatched {_mismatchedBlocks}";

        private const int MaxDetailRequestsPerCheck = 8;
        private int _detailRequests;
        private int _detailLines;

        /// <summary>Set by the session: sends a message to the host (reliable).</summary>
        public Action<Core.Protocol.IMessage> SendToHost;

        /// <summary>Logs exactly which members (or elements) differ from the host.</summary>
        public void OnDetail(CheckDetail detail)
        {
            foreach (CheckDetail.Item item in detail.Items)
            {
                List<object> items = detail.Containers ? _containers : _objects;
                object local = item.Id < items.Count ? items[(int)item.Id] : null;
                if (local == null)
                {
                    LogDetail($"#{item.Id}: missing on the client");
                    continue;
                }

                string label = $"{(detail.Containers ? "container" : "object")} #{item.Id} {local.GetType().Name} " +
                               $"{(local as TaleWorlds.ObjectSystem.MBObjectBase)?.StringId}{(item.Clean ? "" : " (host: not clean)")}" +
                               (detail.Containers ? $" owned by {OwnerOf(local)}" : "");
                if (detail.Containers)
                {
                    StateHash.ContainerDetail(local, this, out ulong[] hashes, out string[] previews);
                    if (hashes.Length != item.Hashes.Length) LogDetail($"{label}: {item.Hashes.Length} elements on host, {hashes.Length} here");
                    for (int i = 0; i < Math.Min(hashes.Length, item.Hashes.Length); i++)
                    {
                        if (hashes[i] != item.Hashes[i])
                        {
                            LogDetail($"{label}: element {i}: host '{item.Previews[i]}', here '{previews[i]}'");
                            break;
                        }
                    }
                }
                else
                {
                    StateHash.ObjectDetail(local, this, out ulong[] hashes, out string[] previews, out string[] names);
                    for (int i = 0; i < Math.Min(hashes.Length, item.Hashes.Length); i++)
                    {
                        if (hashes[i] != item.Hashes[i]) LogDetail($"{label}: {names[i]}: host '{item.Previews[i]}', here '{previews[i]}'");
                    }
                }
            }
        }

        /// <summary>Diagnostics only: which object member holds this container (a full scan).</summary>
        private string OwnerOf(object container)
        {
            foreach (object obj in _objects)
            {
                if (obj == null) continue;
                ClassInfo info = ClassInfo.For(obj.GetType());
                foreach (MemberAccess m in info.Members)
                {
                    if (m.Codec.Kind == ValueKind.Container && ReferenceEquals(m.Get(obj), container))
                    {
                        return $"{obj.GetType().Name} {(obj as TaleWorlds.ObjectSystem.MBObjectBase)?.StringId}.{m.Name}";
                    }
                }
            }
            return "?";
        }

        private void LogDetail(string text)
        {
            if (_detailLines++ < 300) ModLog.Error("[Check] " + text);
        }
        private uint _lastSequence;
        private long _batches, _ops, _bytes, _errors;

        public long ObjectsCreated { get; private set; }

        public ClientStateApplier(WorldGraph graph)
        {
            _objects = new List<object>(graph.Objects);
            _containers = new List<object>(graph.Containers);
            for (int i = 0; i < _objects.Count; i++) _objectIds[_objects[i]] = i;
            for (int i = 0; i < _containers.Count; i++) _containerIds[_containers[i]] = i;
            foreach (object obj in _objects) IndexRoster(obj);
        }

        public string Stats =>
            $"{_batches} batches, {_ops} ops, {_bytes / 1024.0:F1} KB, {ObjectsCreated} objects created, {PartiesRemoved} parties removed, {_errors} errors, {CheckStats}, " +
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
                DiagnoseRoster(touched, batch.Sequence);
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

        private int _rosterDiagnostics;

        /// <summary>
        /// Diagnostics: a roster whose counted elements include an empty one (an item without item, a
        /// troop without character, a hero character without hero) — an NRE in its cached stats.
        /// </summary>
        private void DiagnoseRoster(object roster, uint sequence)
        {
            if (_rosterDiagnostics >= 10) return;
            Array data;
            int count;
            Func<int, bool> isEmpty;
            if (roster is TaleWorlds.CampaignSystem.Roster.ItemRoster items)
            {
                var elements = (TaleWorlds.Core.ItemRosterElement[])ItemRosterData.GetValue(items);
                data = elements;
                count = items.Count;
                isEmpty = i => elements[i].EquipmentElement.Item == null;
            }
            else if (roster is TaleWorlds.CampaignSystem.Roster.TroopRoster troops)
            {
                var elements = (TaleWorlds.CampaignSystem.Roster.TroopRosterElement[])TroopRosterData.GetValue(troops);
                data = elements;
                count = troops.Count;
                isEmpty = i => elements[i].Character == null || (elements[i].Character.IsHero && elements[i].Character.HeroObject == null);
            }
            else
            {
                return;
            }
            var empty = new List<int>();
            for (int i = 0; i < count && data != null && i < data.Length; i++)
            {
                if (isEmpty(i)) empty.Add(i);
            }
            if (data != null && empty.Count == 0 && count <= data.Length) return;
            _rosterDiagnostics++;
            int arrayId = data != null && _containerIds.TryGetValue(data, out int id) ? id : -1;
            // Ask the host how its copy looks right now (logged by OnDetail).
            if (SendToHost != null && _objectIds.TryGetValue(roster, out int rosterId))
            {
                SendToHost(new CheckDetailRequest { Containers = false, Start = (uint)(rosterId / StateCheck.BlockSize * StateCheck.BlockSize), Mask = 1u << (rosterId % StateCheck.BlockSize) });
                if (arrayId >= 0)
                {
                    SendToHost(new CheckDetailRequest { Containers = true, Start = (uint)(arrayId / StateCheck.BlockSize * StateCheck.BlockSize), Mask = 1u << (arrayId % StateCheck.BlockSize) });
                }
            }
            ModLog.Error($"[State] {roster.GetType().Name} #{(_objectIds.TryGetValue(roster, out int rid) ? rid : -1)} in batch {sequence}: count {count}, " +
                         $"array #{arrayId} length {data?.Length.ToString() ?? "null"}, empty elements at [{string.Join(",", empty.Take(10))}], " +
                         $"owner {OwnerOfObject(roster)}");
        }

        private int _replacedArrays;

        /// <summary>Diagnostics only: which object member references this object (a full scan).</summary>
        private string OwnerOfObject(object target)
        {
            foreach (object obj in _objects)
            {
                if (obj == null) continue;
                ClassInfo info = ClassInfo.For(obj.GetType());
                foreach (MemberAccess m in info.Members)
                {
                    if (m.Codec.Kind == ValueKind.Object && ReferenceEquals(m.Get(obj), target))
                    {
                        return $"{obj.GetType().Name} {(obj as TaleWorlds.ObjectSystem.MBObjectBase)?.StringId}.{m.Name}";
                    }
                }
            }
            return "?";
        }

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
            _objectIds[created] = id;
            _createdThisBatch.Add(created);
            ObjectsCreated++;
        }

        private void CreateContainer(NetDataReader r, NetReaderAdapter adapter)
        {
            int id = (int)r.GetVarUInt();
            Type type = ReadType(adapter);
            int arrayLength = (int)r.GetVarUInt();
            object container = ContainerInfo.For(type).Create(arrayLength);
            Place(_containers, id, container);
            _containerIds[container] = id;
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
                if (info.Excluded[index]) continue;
                // A party joining or leaving an army's formation: the leader's list of attached
                // parties is a cache the loader builds; keep it in step (new objects get it from
                // their load callbacks).
                if (member.Name == AttachedToMember && target is TaleWorlds.CampaignSystem.Party.MobileParty party && !_createdThisBatch.Contains(target))
                {
                    Materializer.Reattach(party, value as TaleWorlds.CampaignSystem.Party.MobileParty);
                }
                else
                {
                    member.Set(target, value);
                }
            }
        }

        private const string AttachedToMember = "MobileParty._attachedTo";

        private void SetContainer(NetDataReader r, NetReaderAdapter adapter)
        {
            int id = (int)r.GetVarUInt();
            object container = Container(id);
            object result = ContainerInfo.For(container.GetType()).ReadInto(r, container, this, adapter);
            if (!ReferenceEquals(result, container))
            {
                // A host array never changes length; a different length means the numbering is off, and
                // whatever holds the old array keeps it.
                if (_replacedArrays++ < 10) ModLog.Error($"[State] Container #{id} {container.GetType().Name} arrived with another length; replaced");
                _containers[id] = result;
                _containerIds.Remove(container);
                _containerIds[result] = id;
            }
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

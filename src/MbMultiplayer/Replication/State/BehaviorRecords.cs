using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Campaign behaviors keep their state outside the world graph and hand it to the save system only
    /// through SyncData. Saving gives the live values themselves (a behavior's dictionary, not a copy),
    /// so a behavior's state is its list of records key → value, read with a saving data store and
    /// written back with a loading one, exactly as the game's own loader does.
    /// </summary>
    internal static class BehaviorRecords
    {
        /// <summary>Behaviors whose state is replicated, by StringId (the type name), in the manager's order.</summary>
        public static List<CampaignBehaviorBase> Replicated(Campaign campaign)
        {
            var result = new List<CampaignBehaviorBase>();
            var seen = new HashSet<string>();
            foreach (CampaignBehaviorBase behavior in campaign.CampaignBehaviorManager.GetBehaviors<CampaignBehaviorBase>())
            {
                if (ReplicationExclusions.IsLocalBehavior(behavior.GetType().Name)) continue;
                if (!seen.Add(behavior.StringId))
                {
                    ModLog.Error($"[Behaviors] Two behaviors with the id {behavior.StringId}; only the first is replicated");
                    continue;
                }
                result.Add(behavior);
            }
            return result;
        }

        public static CampaignBehaviorBase Find(Campaign campaign, string id) =>
            campaign.CampaignBehaviorManager.GetBehaviors<CampaignBehaviorBase>().FirstOrDefault(b => b.StringId == id);

        /// <summary>The behavior's records as saving sees them, without the keys local to each game.</summary>
        public static List<KeyValuePair<string, object>> Snapshot(CampaignBehaviorBase behavior, bool includeLocal = false)
        {
            var store = new SavingStore();
            behavior.SyncData(store);
            if (includeLocal) return store.Records;
            string type = behavior.GetType().Name;
            store.Records.RemoveAll(r => ReplicationExclusions.IsLocalBehaviorKey(type, r.Key));
            return store.Records;
        }

        /// <summary>
        /// Gives the behavior new values for some records. The behavior's SyncData runs in loading mode
        /// with all its records (the given ones, the others at their current values): some behaviors
        /// treat a missing record as "reset to default".
        /// </summary>
        public static void Load(CampaignBehaviorBase behavior, IEnumerable<KeyValuePair<string, object>> changed)
        {
            var records = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> r in Snapshot(behavior, includeLocal: true)) records[r.Key] = r.Value;
            foreach (KeyValuePair<string, object> r in changed) records[r.Key] = r.Value;
            behavior.SyncData(new LoadingStore(records));
        }

        /// <summary>Records of one behavior in the order SyncData visits them.</summary>
        private sealed class SavingStore : IDataStore
        {
            public readonly List<KeyValuePair<string, object>> Records = new List<KeyValuePair<string, object>>();
            private readonly HashSet<string> _keys = new HashSet<string>();

            public bool IsSaving => true;
            public bool IsLoading => false;

            public bool SyncData<T>(string key, ref T data)
            {
                // The game's store asserts on duplicates; keep the first, as its loader would read it.
                if (_keys.Add(key)) Records.Add(new KeyValuePair<string, object>(key, data));
                return true;
            }
        }

        private sealed class LoadingStore : IDataStore
        {
            private readonly Dictionary<string, object> _records;

            public LoadingStore(Dictionary<string, object> records) => _records = records;

            public bool IsSaving => false;
            public bool IsLoading => true;

            public bool SyncData<T>(string key, ref T data)
            {
                if (!_records.TryGetValue(key, out object value)) return false;
                data = (T)value;
                return true;
            }
        }
    }

    /// <summary>
    /// How one record's value is hashed and sent. A container is compared by its contents (behaviors
    /// may hand saving a fresh copy every time) and sent by reference with its contents; anything else
    /// is a value of the record's runtime type (an object reference, a string, a boxed struct).
    /// </summary>
    internal static class RecordCodec
    {
        private static readonly TypeCodec AnyValue = TypeCodec.For(typeof(object));
        private const byte NullTag = 0, ContainerTag = 1, ValueTag = 2;

        public static bool IsContainer(object value) => value != null && SaveSystemAccess.IsContainer(value.GetType(), out _);

        public static ulong Hash(object value, IRefHasher refs)
        {
            if (value == null) return 0x9E3779B97F4A7C15UL;
            if (IsContainer(value)) return Fnv.Mix(11, ContainerInfo.For(value.GetType()).Hash(value, refs));
            return AnyValue.Hash(value, refs);
        }

        /// <summary>Hash of a whole behavior's records (the desync check).</summary>
        public static ulong Hash(IEnumerable<KeyValuePair<string, object>> records, IRefHasher refs)
        {
            ulong h = Fnv.Offset;
            foreach (KeyValuePair<string, object> r in records.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                h = Fnv.String(h, r.Key);
                h = Fnv.Mix(h, Hash(r.Value, refs));
            }
            return h;
        }

        public static void Write(NetDataWriter w, object value, IRefEncoder refs, NetWriterAdapter adapter)
        {
            if (value == null)
            {
                w.Put(NullTag);
            }
            else if (IsContainer(value))
            {
                w.Put(ContainerTag);
                w.PutVarUInt((uint)refs.ContainerId(value));
            }
            else
            {
                w.Put(ValueTag);
                AnyValue.Write(w, value, refs, adapter);
            }
        }

        public static object Read(NetDataReader r, IRefDecoder refs, NetReaderAdapter adapter)
        {
            byte tag = r.GetByte();
            switch (tag)
            {
                case NullTag: return null;
                case ContainerTag: return refs.Container((int)r.GetVarUInt());
                case ValueTag: return AnyValue.Read(r, refs, adapter);
                default: throw new ProtocolException("bad record tag " + tag);
            }
        }
    }
}

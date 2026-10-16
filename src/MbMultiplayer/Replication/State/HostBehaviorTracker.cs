using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Host side: finds changed campaign behavior state (BehaviorRecords). Each replicated behavior is
    /// read through its SyncData every <see cref="Interval"/> seconds and its records compared with
    /// the hashes of what was last sent. Objects and containers nested inside records are registered
    /// with the master tracker by hashing, so the general sweep follows their own changes.
    /// </summary>
    internal sealed class HostBehaviorTracker
    {
        public const double Interval = 5.0;
        private const int MaxPerFrame = 4;

        /// <summary>Every this many reads of a behavior, clients get its hash to compare (desync check).</summary>
        private const int CheckEvery = 6;

        public sealed class Tracked
        {
            public CampaignBehaviorBase Behavior;
            public string Id;
            public readonly Dictionary<string, object> Values = new Dictionary<string, object>();
            public readonly Dictionary<string, ulong> Hashes = new Dictionary<string, ulong>();
            public double Due;
            public int Reads;
            public long ChangedRecords;
            public long Bytes; // written for clients (uncompressed), including new nested objects
            public double Milliseconds;
            public bool Failed;
        }

        private readonly IRefHasher _master;
        private readonly List<Tracked> _tracked = new List<Tracked>();
        private readonly Dictionary<string, Tracked> _byId = new Dictionary<string, Tracked>();
        private readonly List<KeyValuePair<string, object>> _changed = new List<KeyValuePair<string, object>>();
        private readonly Stopwatch _watch = new Stopwatch();
        private int _cursor;

        public HostBehaviorTracker(IRefHasher master)
        {
            _master = master;
        }

        public bool Started => _tracked.Count > 0;
        public int Count => _tracked.Count;

        public Tracked Find(string id) => _byId.TryGetValue(id, out Tracked t) ? t : null;

        /// <summary>Takes the baseline of every replicated behavior (right after the first capture).</summary>
        public void Start(Campaign campaign, double now)
        {
            if (Started) return;
            List<CampaignBehaviorBase> behaviors = BehaviorRecords.Replicated(campaign);
            for (int i = 0; i < behaviors.Count; i++)
            {
                // Spread the reads over the interval.
                var t = new Tracked { Behavior = behaviors[i], Id = behaviors[i].StringId, Due = now + Interval * (i + 1) / behaviors.Count };
                _tracked.Add(t);
                _byId[t.Id] = t;
                Read(t, null);
            }
            ModLog.Info($"[Behaviors] Tracking {_tracked.Count} campaign behaviors, {_tracked.Sum(t => t.Values.Count)} records");
        }

        /// <summary>Reads the behaviors that are due (a few per frame); reports changed records.</summary>
        public void Tick(double now, Action<Tracked, List<KeyValuePair<string, object>>, bool> onChanged)
        {
            for (int n = 0; n < _tracked.Count && n < MaxPerFrame; n++)
            {
                if (_cursor >= _tracked.Count) _cursor = 0;
                Tracked t = _tracked[_cursor];
                if (t.Due > now) return; // in due order: they are read round-robin at a fixed interval
                _cursor++;
                t.Due = now + Interval;
                Read(t, onChanged);
            }
        }

        /// <summary>Reads every behavior now (before capturing the world for a joining player).</summary>
        public void UpdateAll(Action<Tracked, List<KeyValuePair<string, object>>, bool> onChanged)
        {
            foreach (Tracked t in _tracked) Read(t, onChanged);
        }

        public IEnumerable<Tracked> All => _tracked;

        /// <summary>The records as last read (and sent), for a client that needs all of them.</summary>
        public List<KeyValuePair<string, object>> Records(Tracked t) => t.Values.ToList();

        /// <summary>Hash of the records as last sent, in a client's numbering.</summary>
        public static ulong Hash(Tracked t, IRefHasher refs) => RecordCodec.Hash(t.Values, refs);

        private void Read(Tracked t, Action<Tracked, List<KeyValuePair<string, object>>, bool> onChanged)
        {
            if (t.Failed) return;
            _watch.Restart();
            List<KeyValuePair<string, object>> records;
            try
            {
                records = BehaviorRecords.Snapshot(t.Behavior);
            }
            catch (Exception ex)
            {
                t.Failed = true;
                ModLog.Error($"[Behaviors] Reading {t.Id} failed; it is no longer replicated", ex);
                return;
            }

            _changed.Clear();
            foreach (KeyValuePair<string, object> record in records)
            {
                ulong hash;
                try
                {
                    hash = RecordCodec.Hash(record.Value, _master);
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Behaviors] {t.Id}.{record.Key} ({record.Value?.GetType().Name}) cannot be replicated", ex);
                    continue;
                }
                // Same contents is no change, even in a fresh copy (some behaviors build one for saving):
                // clients keep the value they have, and so does this record.
                if (t.Hashes.TryGetValue(record.Key, out ulong old) && old == hash) continue;
                t.Hashes[record.Key] = hash;
                t.Values[record.Key] = record.Value;
                _changed.Add(record);
            }
            t.Reads++;
            if (onChanged != null) t.ChangedRecords += _changed.Count; // the baseline is not a change
            t.Milliseconds += _watch.Elapsed.TotalMilliseconds;
            if (onChanged != null && (_changed.Count > 0 || t.Reads % CheckEvery == 0)) onChanged(t, _changed, t.Reads % CheckEvery == 0);
        }

        public string Describe(int top)
        {
            string busiest = string.Join(", ", _tracked.Where(t => t.ChangedRecords > 0).OrderByDescending(t => t.ChangedRecords).Take(top)
                .Select(t => $"{t.Id}={t.ChangedRecords} ({t.Bytes / 1024.0:F1} KB)"));
            string slowest = string.Join(", ", _tracked.OrderByDescending(t => t.Milliseconds / Math.Max(1, t.Reads)).Take(3)
                .Select(t => $"{t.Id} {t.Milliseconds / Math.Max(1, t.Reads):F2} ms"));
            return $"{_tracked.Count} behaviors, {_tracked.Sum(t => t.Reads)} reads, {_tracked.Sum(t => t.Bytes) / 1024.0:F1} KB written; " +
                   $"changed records: {busiest}; slowest reads: {slowest}";
        }
    }
}

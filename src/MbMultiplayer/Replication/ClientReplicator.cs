using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Replication;
using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Map;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Library;

namespace MbMultiplayer.Replication
{
    /// <summary>
    /// Client side of M2 replication: applies the host's clock and party positions every frame and
    /// computes this player's own fog of war (party visibility around the local main party).
    /// </summary>
    [UsesGameApi]
    internal sealed class ClientReplicator
    {
        private const double VisibilityInterval = 0.25;

        private ClientPartyView _view;
        private readonly Dictionary<uint, MobileParty> _parties = new Dictionary<uint, MobileParty>();
        private readonly HashSet<uint> _unknownIds = new HashSet<uint>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _nextVisibility;
        private double _lastReindex;
        private double _nextPrune;

        private static readonly MethodInfo BearingSetter = GameApi.Setter(typeof(MobileParty), "Bearing");
        private static readonly FieldInfo TickData = GameApi.Field(typeof(Campaign), "_tickData");
        private static readonly MethodInfo GameUpdateVisibility = GameApi.Method(TickData?.FieldType, "UpdateVisibilitiesAroundMainParty");
        private long _snapshots, _entries;

        public void OnMessage(IMessage message)
        {
            switch (message)
            {
                case ReplicationConfig config:
                    _view = new ClientPartyView(config.Quantizer);
                    IndexParties();
                    ModLog.Info($"[Repl] Config: map ({config.MapMinX:F0},{config.MapMinY:F0})-({config.MapMaxX:F0},{config.MapMaxY:F0}), " +
                                $"{config.SnapshotsPerSecond} Hz, {_parties.Count} local parties");
                    break;
                case PartySnapshot snapshot when _view != null:
                    _snapshots++;
                    _entries += snapshot.Entries.Count;
                    _view.Apply(snapshot, _clock.Elapsed.TotalSeconds);
                    break;
                case StateDigest digest:
                    CheckDigest(digest);
                    break;
            }
        }

        public void Tick(float dt)
        {
            if (_view == null || Campaign.Current == null) return;

            Diagnostics.Watchdog.Step = "client positions";
            _view.Advance(dt);
            ApplyClock();
            ApplyPositions();
            Diagnostics.Watchdog.Step = "client visibility";

            double now = _clock.Elapsed.TotalSeconds;
            if (now >= _nextVisibility)
            {
                _nextVisibility = now + VisibilityInterval;
                UpdateVisibility();
            }
            if (now >= _nextPrune)
            {
                _nextPrune = now + 2.0;
                // The host re-sends every party at least every 6 s; older tracks are destroyed parties.
                if (_view.PruneStale(now, 15.0) > 0) _unknownIds.RemoveWhere(id => !_view.Tracks.ContainsKey(id));
            }
        }

        private void IndexParties()
        {
            _parties.Clear();
            foreach (MobileParty party in MobileParty.All)
            {
                _parties[party.Id.SubId] = party;
            }
        }

        private void ApplyClock()
        {
            if (!_view.HasTime) return;
            CampaignClock.Ticks = _view.DisplayTicks;

            // Mirror the host's speed for the time controls display; the player cannot change it (R10).
            var mode = (CampaignTimeControlMode)_view.TimeMode;
            if (Campaign.Current.TimeControlMode != mode)
            {
                Campaign.Current.SetTimeControlModeLock(false);
                Campaign.Current.TimeControlMode = mode;
            }
            Campaign.Current.SetTimeControlModeLock(true);
        }

        private void ApplyPositions()
        {
            foreach (KeyValuePair<uint, ClientPartyView.Track> pair in _view.Tracks)
            {
                ClientPartyView.Track t = pair.Value;
                if (!t.Dirty) continue;
                t.Dirty = false;

                if (!_parties.TryGetValue(pair.Key, out MobileParty party))
                {
                    // Possibly created by the state channel since the last index: rebuild at most once a second.
                    double now = _clock.Elapsed.TotalSeconds;
                    if (now - _lastReindex > 1.0)
                    {
                        _lastReindex = now;
                        IndexParties();
                    }
                    if (!_parties.TryGetValue(pair.Key, out party))
                    {
                        _unknownIds.Add(pair.Key);
                        t.Dirty = true; // retry later
                        continue;
                    }
                }
                // Found (possibly via an index rebuilt for another party): no longer unknown.
                if (_unknownIds.Count > 0) _unknownIds.Remove(pair.Key);
                Vec2 previous = party.Position.ToVec2();
                var next = new Vec2(t.X, t.Y);
                party.Position = new CampaignVec2(next, party.Position.IsOnLand);

                // Bearing is host-only AI state; the client derives the facing from the motion.
                Vec2 delta = next - previous;
                if (delta.LengthSquared > 1e-6f) BearingSetter.Invoke(party, new object[] { delta.Normalized() });
            }
        }

        /// <summary>
        /// Fog of war around the local main party (parties, settlements, wreckages) by the game's own
        /// rule, which it runs from Campaign.RealTick; that does not run on a client.
        /// </summary>
        private void UpdateVisibility()
        {
            if (MobileParty.MainParty == null) return;
            GameUpdateVisibility.Invoke(TickData.GetValue(Campaign.Current), null);
        }

        private void CheckDigest(StateDigest digest)
        {
            int localCount = MobileParty.All.Count;
            ulong localHash = Digest.HashIds(MobileParty.All.Select(p => p.Id.SubId));
            bool match = localCount == digest.PartyCount && localHash == digest.PartySetHash;
            if (_unknownIds.Count > 0)
            {
                var localIds = new HashSet<uint>(MobileParty.All.Select(p => p.Id.SubId));
                int presentLocally = _unknownIds.Count(localIds.Contains);
                uint sample = _unknownIds.First();
                ModLog.Info($"[Repl] Unknown ids: {_unknownIds.Count}, of which present in MobileParty.All {presentLocally}; " +
                            $"sample {sample}: track age {(_view.Tracks.TryGetValue(sample, out var tr) ? (_clock.Elapsed.TotalSeconds - tr.LastUpdate).ToString("F1") : "none")} s");
            }
            string clock = _view != null ? $"clock lag {(digest.CampaignTicks - _view.DisplayTicks) / (double)CampaignClock.TicksPerSecond:F1} campaign-s" : "";
            ModLog.Info($"[Repl] Digest {(match ? "OK" : "MISMATCH")}: parties host {digest.PartyCount}, local {localCount}, " +
                        $"unknown ids now {_unknownIds.Count}; {clock}; received {_snapshots} snapshots, {_entries} entries; " +
                        $"state: {Session.CoopSession.ClientStateStats}");
        }
    }
}

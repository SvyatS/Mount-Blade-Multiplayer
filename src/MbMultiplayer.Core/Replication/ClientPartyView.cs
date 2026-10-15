using System;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Replication
{
    /// <summary>
    /// Client side of party replication: turns irregular, possibly lost or reordered snapshots into
    /// smooth per-frame positions and a smoothly advancing campaign clock.
    ///
    /// Each party moves toward its latest known position at the speed needed to arrive by the time
    /// the next update is expected (so motion is continuous at about one update interval of delay).
    /// Large jumps (entering a settlement, teleports) snap.
    /// </summary>
    public sealed class ClientPartyView
    {
        /// <summary>Distance above which a correction snaps instead of gliding (map units).</summary>
        public float SnapDistance = 8f;

        private readonly PositionQuantizer _quantizer;
        private readonly Dictionary<uint, Track> _tracks = new Dictionary<uint, Track>();

        private long _targetTicks;
        private double _displayTicks;
        private double _ticksPerSecond;
        private double _lastHeaderTime = -1;
        private bool _hasTime;

        public sealed class Track
        {
            public float X, Y;              // displayed
            public float TargetX, TargetY;  // latest received
            public float SpeedPerSecond;    // map units per real second toward the target
            public bool Active;
            public ushort LastSeq;
            public double LastUpdate;
            public bool Dirty;              // displayed position changed since the last DrainDirty
        }

        public ClientPartyView(PositionQuantizer quantizer)
        {
            _quantizer = quantizer;
        }

        public IReadOnlyDictionary<uint, Track> Tracks => _tracks;

        public byte TimeMode { get; private set; }

        /// <summary>Campaign time to display, in campaign ticks.</summary>
        public long DisplayTicks => (long)_displayTicks;

        public bool HasTime => _hasTime;

        public void Apply(PartySnapshot snapshot, double now)
        {
            ApplyTime(snapshot, now);

            foreach (PartyEntry e in snapshot.Entries)
            {
                float x = _quantizer.DequantizeX(e.X), y = _quantizer.DequantizeY(e.Y);
                if (!_tracks.TryGetValue(e.PartyId, out Track t))
                {
                    _tracks[e.PartyId] = new Track
                    {
                        X = x, Y = y, TargetX = x, TargetY = y, Active = e.Active,
                        LastSeq = snapshot.Seq, LastUpdate = now, Dirty = true,
                    };
                    continue;
                }

                // Reordered packet: an older position must not overwrite a newer one.
                if (!PartySnapshot.IsNewer(snapshot.Seq, t.LastSeq)) continue;

                double interval = Math.Max(0.05, Math.Min(now - t.LastUpdate, 6.0));
                float dx = x - t.X, dy = y - t.Y;
                float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                if (distance > SnapDistance)
                {
                    t.X = x;
                    t.Y = y;
                    t.SpeedPerSecond = 0f;
                    t.Dirty = true;
                }
                else
                {
                    t.SpeedPerSecond = (float)(distance / interval);
                }

                t.TargetX = x;
                t.TargetY = y;
                if (t.Active != e.Active) t.Dirty = true;
                t.Active = e.Active;
                t.LastSeq = snapshot.Seq;
                t.LastUpdate = now;
            }
        }

        private void ApplyTime(PartySnapshot s, double now)
        {
            TimeMode = s.TimeMode;
            if (!_hasTime)
            {
                _hasTime = true;
                _targetTicks = s.CampaignTicks;
                _displayTicks = s.CampaignTicks;
                _lastHeaderTime = now;
                return;
            }
            if (s.CampaignTicks <= _targetTicks) return; // stale or paused

            double dt = now - _lastHeaderTime;
            if (dt > 0.01)
            {
                double rate = (s.CampaignTicks - _targetTicks) / dt;
                // Smooth the rate estimate; jitter in packet arrival must not make the clock stutter.
                _ticksPerSecond = _ticksPerSecond <= 0 ? rate : _ticksPerSecond * 0.7 + rate * 0.3;
                _lastHeaderTime = now;
            }
            _targetTicks = s.CampaignTicks;
        }

        /// <summary>Advances displayed positions and the clock by one frame.</summary>
        public void Advance(float dt)
        {
            if (_hasTime)
            {
                if (_targetTicks - _displayTicks > _ticksPerSecond * 2 + 1)
                {
                    _displayTicks = _targetTicks; // far behind (e.g. after a hitch): catch up at once
                }
                else
                {
                    _displayTicks = Math.Min(_targetTicks, _displayTicks + _ticksPerSecond * dt);
                }
            }

            foreach (Track t in _tracks.Values)
            {
                if (t.X == t.TargetX && t.Y == t.TargetY) continue;
                float dx = t.TargetX - t.X, dy = t.TargetY - t.Y;
                float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                float step = t.SpeedPerSecond * dt;
                if (step <= 0f || step >= distance)
                {
                    t.X = t.TargetX;
                    t.Y = t.TargetY;
                }
                else
                {
                    t.X += dx / distance * step;
                    t.Y += dy / distance * step;
                }
                t.Dirty = true;
            }
        }

        public void Forget(uint partyId) => _tracks.Remove(partyId);

        /// <summary>
        /// Drops parties the host stopped sending (destroyed). The host refreshes every party at
        /// least every few seconds, so a track this old belongs to a party that no longer exists.
        /// </summary>
        public int PruneStale(double now, double maxAgeSeconds)
        {
            List<uint> stale = null;
            foreach (KeyValuePair<uint, Track> pair in _tracks)
            {
                if (now - pair.Value.LastUpdate > maxAgeSeconds) (stale ?? (stale = new List<uint>())).Add(pair.Key);
            }
            if (stale == null) return 0;
            foreach (uint id in stale) _tracks.Remove(id);
            return stale.Count;
        }
    }
}

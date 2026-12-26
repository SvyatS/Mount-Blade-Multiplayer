using MbMultiplayer.Core.Replication;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Core.Transport;
using MbMultiplayer.Session;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Library;

namespace MbMultiplayer.Replication
{
    /// <summary>
    /// Host side of M2 replication: campaign clock and party positions to every in-game player,
    /// with per-player relevance (parties the player could see get full rate).
    /// </summary>
    internal sealed class HostReplicator
    {
        public const int SnapshotsPerSecond = 10;
        private const double DigestInterval = 3.0;
        private const double StatsInterval = 10.0;

        /// <summary>Beyond the game's maximum seeing range, so parties are known before they appear.</summary>
        private const float RelevanceMargin = 10f;

        private readonly ServerSession _server;
        private readonly SnapshotPlanner _planner = new SnapshotPlanner();
        private readonly Dictionary<RemotePlayer, SnapshotPlanner.ClientView> _views = new Dictionary<RemotePlayer, SnapshotPlanner.ClientView>();
        private readonly Dictionary<RemotePlayer, long> _bytesSent = new Dictionary<RemotePlayer, long>();
        private readonly PositionQuantizer _quantizer;
        private readonly ReplicationConfig _config;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<PartyState> _world = new List<PartyState>();
        private readonly List<(MobileParty Party, uint Id)> _parties = new List<(MobileParty, uint)>();
        private double _nextSnapshot, _nextDigest, _nextStats = StatsInterval;
        private int _sendErrors;

        public HostReplicator(ServerSession server)
        {
            _server = server;
            Vec2 min = Campaign.MapMinimumPosition, max = Campaign.MapMaximumPosition;
            _config = new ReplicationConfig
            {
                MapMinX = min.x, MapMinY = min.y, MapMaxX = max.x, MapMaxY = max.y,
                SnapshotsPerSecond = SnapshotsPerSecond,
            };
            _quantizer = _config.Quantizer;
            ModLog.Info($"[Repl] Host replicator: map ({min.x:F0},{min.y:F0})-({max.x:F0},{max.y:F0}), " +
                        $"precision {_quantizer.MaxErrorX:F4}, {SnapshotsPerSecond} Hz");
            CheckIdUniqueness();
        }

        public void AddPlayer(RemotePlayer player)
        {
            _views[player] = new SnapshotPlanner.ClientView();
            _bytesSent[player] = 0;
            _server.Send(player, _config);
        }

        public void RemovePlayer(RemotePlayer player)
        {
            _views.Remove(player);
            _bytesSent.Remove(player);
        }

        public void Tick()
        {
            if (_views.Count == 0) return;
            double now = _clock.Elapsed.TotalSeconds;

            if (now >= _nextSnapshot)
            {
                _nextSnapshot = now + 1.0 / SnapshotsPerSecond;
                SendSnapshots(now);
            }
            if (now >= _nextDigest)
            {
                _nextDigest = now + DigestInterval;
                SendDigest();
            }
            if (now >= _nextStats)
            {
                _nextStats = now + StatsInterval;
                LogStats();
            }
        }

        private void SendSnapshots(double now)
        {
            CollectWorld();
            long ticks = CampaignClock.Ticks;
            byte mode = (byte)Campaign.Current.TimeControlMode;
            float range = Campaign.Current.Models.MapVisibilityModel.MaximumSeeingRange() + RelevanceMargin;
            float rangeSquared = range * range;

            foreach (KeyValuePair<RemotePlayer, SnapshotPlanner.ClientView> pair in _views)
            {
                RemotePlayer player = pair.Key;
                Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
                MobileParty own = RemoteCaptivity.PartyOf(hero);
                Vec2 center = own?.Position.ToVec2() ?? Vec2.Zero;
                Clan clan = hero?.Clan;

                for (int i = 0; i < _world.Count; i++)
                {
                    PartyState state = _world[i];
                    MobileParty party = _parties[i].Party;
                    state.Relevant = own != null
                                     && (party.Position.ToVec2().DistanceSquared(center) <= rangeSquared
                                         || (clan != null && party.ActualClan == clan));
                    _world[i] = state;
                }

                foreach (PartySnapshot packet in _planner.Plan(pair.Value, _world, now, ticks, mode))
                {
                    try
                    {
                        _bytesSent[player] += _server.SendCounted(player, packet, Delivery.Unreliable);
                    }
                    catch (System.Exception ex)
                    {
                        // One failed packet must not stop the others; the planner re-sends its parties later.
                        if (_sendErrors++ < 5) ModLog.Error($"[Repl] Send to {player.Name} failed ({packet.Entries.Count} entries)", ex);
                    }
                }
            }
        }

        private void CollectWorld()
        {
            _world.Clear();
            _parties.Clear();
            foreach (MobileParty party in MobileParty.All)
            {
                Vec2 p = party.Position.ToVec2();
                uint id = party.Id.SubId;
                _parties.Add((party, id));
                _world.Add(new PartyState
                {
                    PartyId = id,
                    X = _quantizer.QuantizeX(p.x),
                    Y = _quantizer.QuantizeY(p.y),
                    Active = party.IsActive,
                });
            }
        }

        private void SendDigest()
        {
            var digest = new StateDigest
            {
                CampaignTicks = CampaignClock.Ticks,
                PartyCount = MobileParty.All.Count,
                PartySetHash = Digest.HashIds(MobileParty.All.Select(p => p.Id.SubId)),
            };
            foreach (RemotePlayer player in _views.Keys)
            {
                _server.Send(player, digest);
            }
        }

        private void LogStats()
        {
            foreach (KeyValuePair<RemotePlayer, SnapshotPlanner.ClientView> pair in _views)
            {
                SnapshotPlanner.ClientView v = pair.Value;
                ModLog.Info($"[Repl] -> {pair.Key.Name}: total {_bytesSent[pair.Key] / 1024.0:F1} KB, {v.PacketsSent} packets, " +
                            $"{v.EntriesSent} entries; avg {_bytesSent[pair.Key] / _clock.Elapsed.TotalSeconds / 1024.0:F2} KB/s");
            }
        }

        /// <summary>The wire id assumes MBGUID sub ids are unique among parties.</summary>
        private static void CheckIdUniqueness()
        {
            int duplicates = MobileParty.All.GroupBy(p => p.Id.SubId).Count(g => g.Count() > 1);
            if (duplicates > 0)
            {
                ModLog.Error($"[Repl] {duplicates} duplicate party sub ids: replication ids are ambiguous");
            }
        }
    }
}

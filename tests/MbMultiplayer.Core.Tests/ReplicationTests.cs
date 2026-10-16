using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Replication;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MbMultiplayer.Core.Tests
{
    public sealed class ReplicationTests
    {
        private static readonly PositionQuantizer Q = new PositionQuantizer(0f, 0f, 1000f, 1000f);

        [Theory]
        [InlineData(0u)]
        [InlineData(127u)]
        [InlineData(128u)]
        [InlineData(16383u)]
        [InlineData(16384u)]
        [InlineData(uint.MaxValue)]
        public void Varint_round_trips(uint value)
        {
            var w = new NetDataWriter();
            w.PutVarUInt(value);
            Assert.Equal(WireExtensions.VarUIntSize(value), w.Length);
            Assert.Equal(value, new NetDataReader(w).GetVarUInt());
        }

        [Fact]
        public void Quantization_error_is_tiny_and_out_of_range_values_clamp()
        {
            var rnd = new Random(3);
            for (int i = 0; i < 1000; i++)
            {
                float x = (float)rnd.NextDouble() * 1000f;
                Assert.True(Math.Abs(Q.DequantizeX(Q.QuantizeX(x)) - x) <= Q.MaxErrorX + 1e-4f);
            }
            Assert.True(Q.MaxErrorX < 0.01f);
            Assert.Equal(0, Q.QuantizeX(-5f));
            Assert.Equal(ushort.MaxValue, Q.QuantizeX(2000f));
        }

        [Fact]
        public void Snapshot_round_trips()
        {
            var s = new PartySnapshot { Seq = 65535, CampaignTicks = 123456789012L, TimeMode = 3 };
            s.Entries.Add(new PartyEntry { PartyId = 5, X = 1, Y = 2, Active = true });
            s.Entries.Add(new PartyEntry { PartyId = (1u << 26) - 1, X = 65535, Y = 0, Active = false });

            var decoded = (PartySnapshot)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(s)));

            Assert.Equal(s.Seq, decoded.Seq);
            Assert.Equal(s.CampaignTicks, decoded.CampaignTicks);
            Assert.Equal(s.TimeMode, decoded.TimeMode);
            Assert.Equal(s.Entries, decoded.Entries);
        }

        [Fact]
        public void Sequence_comparison_handles_wraparound()
        {
            Assert.True(PartySnapshot.IsNewer(1, 65535));
            Assert.True(PartySnapshot.IsNewer(10, 9));
            Assert.False(PartySnapshot.IsNewer(9, 10));
            Assert.False(PartySnapshot.IsNewer(65535, 1));
        }

        private static List<PartyState> World(int count, Func<int, bool> relevant = null)
        {
            var rnd = new Random(7);
            return Enumerable.Range(0, count).Select(i => new PartyState
            {
                PartyId = (uint)(1000 + i * 37),
                X = (ushort)rnd.Next(65536),
                Y = (ushort)rnd.Next(65536),
                Active = true,
                Relevant = relevant?.Invoke(i) ?? false,
            }).ToList();
        }

        [Fact]
        public void Every_planned_packet_fits_the_budget()
        {
            var planner = new SnapshotPlanner();
            var view = new SnapshotPlanner.ClientView();

            List<PartySnapshot> packets = planner.Plan(view, World(1200), 0, 1, 0);

            Assert.Equal(1200, packets.Sum(p => p.Entries.Count));
            Assert.All(packets, p => Assert.True(MessageCodec.Encode(p).Length <= planner.MaxPacketBytes));
            // ~7 bytes per party: the whole world in about 9 packets, each under LiteNetLib's 1023-byte limit.
            Assert.InRange(packets.Count, 7, 11);
            Assert.All(packets, p => Assert.True(MessageCodec.Encode(p).Length <= 1023));
        }

        [Fact]
        public void Unchanged_parties_are_not_resent_until_their_refresh()
        {
            var planner = new SnapshotPlanner();
            var view = new SnapshotPlanner.ClientView();
            var world = World(50, i => i < 10);
            planner.Plan(view, world, 0.0, 1, 0);

            // Nothing changed: a header-only packet keeps the clock going.
            List<PartySnapshot> quiet = planner.Plan(view, world, 0.1, 2, 0);
            Assert.Single(quiet);
            Assert.Empty(quiet[0].Entries);

            // After the relevant refresh only relevant parties are re-sent; after the far refresh, all
            // (the relevant ones are due again too).
            Assert.Equal(10, planner.Plan(view, world, 1.05, 3, 0).Sum(p => p.Entries.Count));
            Assert.Equal(50, planner.Plan(view, world, 6.05, 4, 0).Sum(p => p.Entries.Count));
        }

        [Fact]
        public void Relevant_changes_go_immediately_far_changes_are_rate_limited()
        {
            var planner = new SnapshotPlanner();
            var view = new SnapshotPlanner.ClientView();
            var world = World(2, i => i == 0);
            planner.Plan(view, world, 0.0, 1, 0);

            world[0] = Moved(world[0]);
            world[1] = Moved(world[1]);
            var ids = planner.Plan(view, world, 0.1, 2, 0).SelectMany(p => p.Entries).Select(e => e.PartyId).ToList();
            Assert.Equal(new[] { world[0].PartyId }, ids);

            ids = planner.Plan(view, world, 2.05, 3, 0).SelectMany(p => p.Entries).Select(e => e.PartyId).ToList();
            Assert.Contains(world[1].PartyId, ids);
        }

        private static PartyState Moved(PartyState p)
        {
            p.X = (ushort)(p.X + 100);
            return p;
        }

        [Fact]
        public void Client_ignores_reordered_older_positions()
        {
            var view = new ClientPartyView(Q);
            view.Apply(Snapshot(seq: 5, ticks: 100, (7, 1000, 1000)), now: 0);
            view.Apply(Snapshot(seq: 7, ticks: 120, (7, 1100, 1000)), now: 0.1);
            view.Apply(Snapshot(seq: 6, ticks: 110, (7, 1050, 1000)), now: 0.15); // late packet

            Assert.Equal(Q.DequantizeX(1100), view.Tracks[7].TargetX);
        }

        [Fact]
        public void Client_glides_to_the_target_and_snaps_on_jumps()
        {
            var view = new ClientPartyView(Q);
            view.Apply(Snapshot(1, 100, (7, 10000, 10000)), 0);
            view.Apply(Snapshot(2, 110, (7, 10050, 10000)), 0.1); // ~0.76 units in 0.1 s

            view.Advance(0.05f);
            ClientPartyView.Track t = view.Tracks[7];
            Assert.True(t.X > Q.DequantizeX(10000) && t.X < t.TargetX, "half way after half the interval");
            view.Advance(0.06f);
            Assert.Equal(t.TargetX, t.X);

            view.Apply(Snapshot(3, 120, (7, 30000, 10000)), 0.2); // ~305 units: a teleport
            Assert.Equal(t.TargetX, t.X);
        }

        [Fact]
        public void Client_clock_advances_smoothly_and_never_passes_the_host()
        {
            var view = new ClientPartyView(Q);
            long ticks = 1_000_000;
            for (int i = 0; i <= 10; i++)
            {
                view.Apply(Snapshot((ushort)(i + 1), ticks + i * 1000), i * 0.1);
            }
            long before = view.DisplayTicks;
            view.Advance(0.05f);
            Assert.True(view.DisplayTicks > before);
            view.Advance(1f);
            Assert.Equal(ticks + 10 * 1000, view.DisplayTicks);
        }

        /// <summary>
        /// The central guarantee: with 30% packet loss and reordering, once the host stops moving the
        /// client converges to exactly the host's positions within the refresh period.
        /// </summary>
        [Fact]
        public void Client_converges_to_host_state_despite_loss_and_reordering()
        {
            var planner = new SnapshotPlanner();
            var serverView = new SnapshotPlanner.ClientView();
            var client = new ClientPartyView(Q);
            var rnd = new Random(11);
            var world = World(400, i => i % 4 == 0);
            var inFlight = new List<PartySnapshot>();

            double now = 0;
            for (int tick = 0; tick < 200; tick++, now += 0.1)
            {
                if (tick < 100)
                {
                    for (int i = 0; i < world.Count; i++)
                    {
                        PartyState p = world[i];
                        p.X = (ushort)(p.X + rnd.Next(-30, 31));
                        p.Y = (ushort)(p.Y + rnd.Next(-30, 31));
                        world[i] = p;
                    }
                }

                foreach (PartySnapshot packet in planner.Plan(serverView, world, now, 1000 + tick, 1))
                {
                    if (rnd.NextDouble() < 0.3) continue; // lost
                    inFlight.Add(packet);
                }
                // Deliver in random order.
                foreach (PartySnapshot packet in inFlight.OrderBy(_ => rnd.Next()).ToList())
                {
                    client.Apply(Roundtrip(packet), now);
                }
                inFlight.Clear();
                client.Advance(0.1f);
            }

            foreach (PartyState p in world)
            {
                ClientPartyView.Track t = client.Tracks[p.PartyId];
                Assert.Equal(Q.DequantizeX(p.X), t.TargetX);
                Assert.Equal(Q.DequantizeY(p.Y), t.TargetY);
            }
        }

        private static PartySnapshot Roundtrip(PartySnapshot s) =>
            (PartySnapshot)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(s)));

        private static PartySnapshot Snapshot(ushort seq, long ticks, params (uint id, ushort x, ushort y)[] entries)
        {
            var s = new PartySnapshot { Seq = seq, CampaignTicks = ticks, TimeMode = 1 };
            foreach (var (id, x, y) in entries) s.Entries.Add(new PartyEntry { PartyId = id, X = x, Y = y, Active = true });
            return s;
        }

        [Fact]
        public void Party_set_hash_is_order_independent_and_sensitive()
        {
            Assert.Equal(Digest.HashIds(new uint[] { 1, 2, 3 }), Digest.HashIds(new uint[] { 3, 1, 2 }));
            Assert.NotEqual(Digest.HashIds(new uint[] { 1, 2, 3 }), Digest.HashIds(new uint[] { 1, 2 }));
            Assert.NotEqual(Digest.HashIds(new uint[] { 1, 1 }), Digest.HashIds(new uint[0]));
        }

        [Fact]
        public void Behavior_check_and_repair_request_round_trip()
        {
            var check = new BehaviorCheck();
            check.Entries.Add(new BehaviorCheck.Entry { BehaviorId = "RecruitmentCampaignBehavior", Hash = 0xFEDCBA9876543210UL });
            check.Entries.Add(new BehaviorCheck.Entry { BehaviorId = "CoopPlayersBehavior", Hash = 7 });
            var got = (BehaviorCheck)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(check)));
            Assert.Equal(check.Entries, got.Entries);

            var repair = (BehaviorRepairRequest)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(new BehaviorRepairRequest { BehaviorId = "AgingCampaignBehavior" })));
            Assert.Equal("AgingCampaignBehavior", repair.BehaviorId);
        }

        [Fact]
        public void Behavior_check_rejects_too_many_entries()
        {
            var w = new NetDataWriter();
            w.Put((ushort)MessageType.BehaviorCheck);
            w.PutVarUInt(BehaviorCheck.MaxEntries + 1);
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }
    }
}

using LiteNetLib.Utils;
using MbMultiplayer.Core.Battle;
using MbMultiplayer.Core.Protocol;
using System;
using System.Linq;
using Xunit;

namespace MbMultiplayer.Core.Tests
{
    public class BattleTests
    {
        private static AgentState RoundTrip(AgentState state, out int bytes)
        {
            var w = new NetDataWriter();
            state.Write(w);
            bytes = w.Length;
            var r = new NetDataReader(w.CopyData());
            AgentState result = AgentState.Read(r);
            Assert.Equal(0, r.AvailableBytes);
            return result;
        }

        [Fact]
        public void FightingAgentSurvivesWithinQuantization()
        {
            var s = new AgentState
            {
                Id = 499, X = 812.37f, Y = 3.02f, Z = -12.6f, MoveYaw = 1.2f, LookYaw = -0.5f, LookPitch = -0.4f,
                InputX = -0.7f, InputY = 1f, Health = 87, Action0 = 12, Progress0 = 0.25f, Action1 = 3071, Progress1 = 0.99f, Flags = 0x1234,
                MainHand = 4, OffHand = -1, Usage = 2,
            };
            AgentState t = RoundTrip(s, out int bytes);
            Assert.Equal(24, bytes);
            Assert.Equal((s.MainHand, s.OffHand, s.Usage), (t.MainHand, t.OffHand, t.Usage));
            Assert.Equal(s.Id, t.Id);
            Assert.InRange(Math.Abs(s.X - t.X), 0, AgentState.PositionStep / 2 + 1e-4);
            Assert.InRange(Math.Abs(s.Y - t.Y), 0, AgentState.PositionStep / 2 + 1e-4);
            Assert.InRange(Math.Abs(s.Z - t.Z), 0, AgentState.PositionStep / 2 + 1e-4);
            Assert.InRange(Math.Abs(s.MoveYaw - t.MoveYaw), 0, 0.0125);
            Assert.InRange(Math.Abs(s.LookYaw + 2 * Math.PI - t.LookYaw), 0, 0.0125);
            Assert.InRange(Math.Abs(s.LookPitch - t.LookPitch), 0, 0.0065);
            Assert.InRange(Math.Abs(s.InputX - t.InputX), 0, 0.005);
            Assert.Equal(1f, t.InputY);
            Assert.Equal((s.Health, s.Action0, s.Action1, s.Flags), (t.Health, t.Action0, t.Action1, t.Flags));
            Assert.InRange(Math.Abs(s.Progress1 - t.Progress1), 0, 0.002);
        }

        [Fact]
        public void IdleAgentIsShort()
        {
            AgentState t = RoundTrip(new AgentState { Id = 1, X = 5, Y = 5, Action0 = -1, Action1 = -1 }, out int bytes);
            Assert.Equal(14, bytes);
            Assert.Equal((-1, -1), (t.Action0, t.Action1));
        }

        [Fact]
        public void PositionsOutsideTheRangeAreClamped()
        {
            AgentState t = RoundTrip(new AgentState { X = -50, Y = 99999, Action0 = -1, Action1 = -1 }, out _);
            Assert.Equal(0f, t.X);
            Assert.Equal(ushort.MaxValue * AgentState.PositionStep, t.Y);
        }

        [Fact]
        public void MessagesSurviveTheCodec()
        {
            var payload = new NetDataWriter();
            for (ushort i = 1; i <= 40; i++) new AgentState { Id = i, Action0 = -1, Action1 = -1 }.Write(payload);
            var states = (BattleStates)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(
                new BattleStates { Battle = 3, Tick = 7, Payload = payload.CopyData() }).CopyData()));
            Assert.Equal((byte)3, states.Battle);
            Assert.Equal(7u, states.Tick);
            Assert.Equal(Enumerable.Range(1, 40), states.States().Select(s => (int)s.Id));

            var spawn = new BattleSpawn();
            spawn.Agents.Add(new AgentSpawn { Id = 3, MountId = 4, Troop = "vlandian_knight", Side = 1, Seed = -9, X = 1, Y = 2, Z = 3, Yaw = 4 });
            var read = (BattleSpawn)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(spawn).CopyData()));
            Assert.Equal(spawn.Agents, read.Agents);
        }
    }
}

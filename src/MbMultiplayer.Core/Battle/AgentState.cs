using LiteNetLib.Utils;
using System;

namespace MbMultiplayer.Core.Battle
{
    /// <summary>
    /// What one agent looks like at one moment, quantized: position to 1/32 m (scenes up to 2 km),
    /// directions to 1.4 degrees, animation progress to 1/255. Written with a mask of what is present,
    /// so a standing soldier costs 14 bytes and a fighting one 24.
    /// </summary>
    public struct AgentState
    {
        public const float PositionStep = 1f / 32f;
        private const float HeightOffset = 512f;

        [Flags]
        private enum Has : byte
        {
            None = 0,
            Input = 1,
            Action0 = 2,
            Action1 = 4,
            Flags = 8,
        }

        public ushort Id;
        public float X, Y, Z;
        /// <summary>Radians, any range; read back in [0, 2π).</summary>
        public float MoveYaw, LookYaw;
        /// <summary>Radians, -π/2..π/2.</summary>
        public float LookPitch;
        /// <summary>Movement relative to the body, each -1..1.</summary>
        public float InputX, InputY;
        public byte Health;
        /// <summary>Equipment slots of the weapons in hand, -1..5, and the way the main one is used, 0..3.</summary>
        public sbyte MainHand, OffHand;
        public byte Usage;
        /// <summary>Animation indices of the two channels, or -1; progress 0..1.</summary>
        public short Action0, Action1;
        public float Progress0, Progress1;
        /// <summary>Attack and defend direction bits of the game's movement flags.</summary>
        public ushort Flags;

        public void Write(NetDataWriter w)
        {
            sbyte ix = Signed(InputX), iy = Signed(InputY);
            Has has = (ix != 0 || iy != 0 ? Has.Input : 0) | (Action0 >= 0 ? Has.Action0 : 0) |
                      (Action1 >= 0 ? Has.Action1 : 0) | (Flags != 0 ? Has.Flags : 0);
            w.Put(Id);
            w.Put((byte)has);
            w.Put(Position(X));
            w.Put(Position(Y));
            w.Put(Position(Z + HeightOffset));
            w.Put(Angle(MoveYaw));
            w.Put(Angle(LookYaw));
            w.Put((sbyte)Math.Round(Clamp(LookPitch / (Math.PI / 2), -1, 1) * 127));
            w.Put(Health);
            w.Put((byte)((MainHand + 1 & 7) | (OffHand + 1 & 7) << 3 | (Usage & 3) << 6));
            if ((has & Has.Input) != 0)
            {
                w.Put(ix);
                w.Put(iy);
            }
            if ((has & Has.Action0) != 0)
            {
                w.Put(Action0);
                w.Put(Unit(Progress0));
            }
            if ((has & Has.Action1) != 0)
            {
                w.Put(Action1);
                w.Put(Unit(Progress1));
            }
            if ((has & Has.Flags) != 0) w.Put(Flags);
        }

        public static AgentState Read(NetDataReader r)
        {
            var s = new AgentState { Id = r.GetUShort(), Action0 = -1, Action1 = -1 };
            var has = (Has)r.GetByte();
            s.X = r.GetUShort() * PositionStep;
            s.Y = r.GetUShort() * PositionStep;
            s.Z = r.GetUShort() * PositionStep - HeightOffset;
            s.MoveYaw = (float)(r.GetByte() * (2 * Math.PI / 256));
            s.LookYaw = (float)(r.GetByte() * (2 * Math.PI / 256));
            s.LookPitch = (float)(r.GetSByte() / 127.0 * (Math.PI / 2));
            s.Health = r.GetByte();
            byte hands = r.GetByte();
            s.MainHand = (sbyte)((hands & 7) - 1);
            s.OffHand = (sbyte)((hands >> 3 & 7) - 1);
            s.Usage = (byte)(hands >> 6);
            if ((has & Has.Input) != 0)
            {
                s.InputX = r.GetSByte() / 127f;
                s.InputY = r.GetSByte() / 127f;
            }
            if ((has & Has.Action0) != 0)
            {
                s.Action0 = r.GetShort();
                s.Progress0 = r.GetByte() / 255f;
            }
            if ((has & Has.Action1) != 0)
            {
                s.Action1 = r.GetShort();
                s.Progress1 = r.GetByte() / 255f;
            }
            if ((has & Has.Flags) != 0) s.Flags = r.GetUShort();
            return s;
        }

        private static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;

        private static ushort Position(float v) => (ushort)Clamp(Math.Round(v / PositionStep), 0, ushort.MaxValue);

        private static byte Angle(float radians) => (byte)((int)Math.Round(radians / (2 * Math.PI) * 256) & 0xFF);

        private static byte Unit(float v) => (byte)Math.Round(Clamp(v, 0, 1) * 255);

        private static sbyte Signed(float v) => (sbyte)Math.Round(Clamp(v, -1, 1) * 127);
    }
}

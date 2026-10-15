using LiteNetLib.Utils;

namespace MbMultiplayer.Core.Protocol
{
    /// <summary>Compact encodings for high-frequency messages.</summary>
    public static class WireExtensions
    {
        /// <summary>LEB128 unsigned varint: 1 byte below 128, 2 below 16384, 3 below 2^21.</summary>
        public static void PutVarUInt(this NetDataWriter writer, uint value)
        {
            while (value >= 0x80)
            {
                writer.Put((byte)(value | 0x80));
                value >>= 7;
            }
            writer.Put((byte)value);
        }

        public static uint GetVarUInt(this NetDataReader reader)
        {
            uint result = 0;
            int shift = 0;
            while (true)
            {
                byte b = reader.GetByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift > 28) throw new ProtocolException("varint too long");
            }
        }

        public static int VarUIntSize(uint value)
        {
            int size = 1;
            while (value >= 0x80)
            {
                value >>= 7;
                size++;
            }
            return size;
        }
    }
}

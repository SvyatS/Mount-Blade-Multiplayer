using LiteNetLib.Utils;
using System;
using TaleWorlds.Library;

namespace MbMultiplayer.Replication.State
{
    /// <summary>Lets the game's own basic-type serializers write into a network buffer.</summary>
    internal sealed class NetWriterAdapter : IWriter
    {
        public NetDataWriter Writer;

        public NetWriterAdapter(NetDataWriter writer) => Writer = writer;

        public void WriteSerializableObject(ISerializableObject serializableObject) => throw new NotSupportedException();
        public void WriteByte(byte value) => Writer.Put(value);
        public void WriteSByte(sbyte value) => Writer.Put(value);
        public void WriteBytes(byte[] bytes) => Writer.Put(bytes);
        public void WriteInt(int value) => Writer.Put(value);
        public void WriteUInt(uint value) => Writer.Put(value);
        public void WriteShort(short value) => Writer.Put(value);
        public void WriteUShort(ushort value) => Writer.Put(value);
        public void WriteString(string value) => Writer.Put(value ?? "");
        public void WriteColor(Color value) { Writer.Put(value.Red); Writer.Put(value.Green); Writer.Put(value.Blue); Writer.Put(value.Alpha); }
        public void WriteBool(bool value) => Writer.Put(value);
        public void WriteFloat(float value) => Writer.Put(value);
        public void WriteDouble(double value) => Writer.Put(value);
        public void WriteULong(ulong value) => Writer.Put(value);
        public void WriteLong(long value) => Writer.Put(value);
        public void WriteVec2(Vec2 vec2) { Writer.Put(vec2.x); Writer.Put(vec2.y); }
        public void WriteVec3(Vec3 vec3) { Writer.Put(vec3.x); Writer.Put(vec3.y); Writer.Put(vec3.z); Writer.Put(vec3.w); }
        public void WriteVec3Int(Vec3i vec3) { Writer.Put(vec3.X); Writer.Put(vec3.Y); Writer.Put(vec3.Z); }
    }

    internal sealed class NetReaderAdapter : IReader
    {
        public NetDataReader Reader;

        public NetReaderAdapter(NetDataReader reader) => Reader = reader;

        public ISerializableObject ReadSerializableObject() => throw new NotSupportedException();
        public int ReadInt() => Reader.GetInt();
        public short ReadShort() => Reader.GetShort();
        public string ReadString() => Reader.GetString();
        public Color ReadColor() => new Color(Reader.GetFloat(), Reader.GetFloat(), Reader.GetFloat(), Reader.GetFloat());
        public bool ReadBool() => Reader.GetBool();
        public float ReadFloat() => Reader.GetFloat();
        public uint ReadUInt() => Reader.GetUInt();
        public ulong ReadULong() => Reader.GetULong();
        public long ReadLong() => Reader.GetLong();
        public byte ReadByte() => Reader.GetByte();
        public byte[] ReadBytes(int length)
        {
            var bytes = new byte[length];
            Reader.GetBytes(bytes, length);
            return bytes;
        }
        public Vec2 ReadVec2() => new Vec2(Reader.GetFloat(), Reader.GetFloat());
        public Vec3 ReadVec3() => new Vec3(Reader.GetFloat(), Reader.GetFloat(), Reader.GetFloat(), Reader.GetFloat());
        public Vec3i ReadVec3Int() => new Vec3i(Reader.GetInt(), Reader.GetInt(), Reader.GetInt());
        public sbyte ReadSByte() => Reader.GetSByte();
        public ushort ReadUShort() => Reader.GetUShort();
        public double ReadDouble() => Reader.GetDouble();
    }

    /// <summary>
    /// An IWriter that only hashes what is written (64-bit FNV-1a). Basic types are hashed through
    /// their own serializers, so the hash covers exactly what would be transmitted.
    /// </summary>
    internal sealed class HashingWriter : IWriter
    {
        public ulong Hash = Fnv.Offset;

        private void Add(ulong value, int bytes)
        {
            for (int i = 0; i < bytes; i++)
            {
                Hash ^= (value >> (i * 8)) & 0xFF;
                Hash *= Fnv.Prime;
            }
        }

        public void WriteSerializableObject(ISerializableObject serializableObject) => throw new NotSupportedException();
        public void WriteByte(byte value) => Add(value, 1);
        public void WriteSByte(sbyte value) => Add((byte)value, 1);
        public void WriteBytes(byte[] bytes) { foreach (byte b in bytes) Add(b, 1); }
        public void WriteInt(int value) => Add((uint)value, 4);
        public void WriteUInt(uint value) => Add(value, 4);
        public void WriteShort(short value) => Add((ushort)value, 2);
        public void WriteUShort(ushort value) => Add(value, 2);
        public void WriteString(string value) => Hash = Fnv.String(Hash, value);
        public void WriteColor(Color value) { WriteFloat(value.Red); WriteFloat(value.Green); WriteFloat(value.Blue); WriteFloat(value.Alpha); }
        public void WriteBool(bool value) => Add(value ? 1u : 0u, 1);
        public void WriteFloat(float value) => Add((uint)BitConverter.ToInt32(BitConverter.GetBytes(value), 0), 4);
        public void WriteDouble(double value) => Add((ulong)BitConverter.DoubleToInt64Bits(value), 8);
        public void WriteULong(ulong value) => Add(value, 8);
        public void WriteLong(long value) => Add((ulong)value, 8);
        public void WriteVec2(Vec2 vec2) { WriteFloat(vec2.x); WriteFloat(vec2.y); }
        public void WriteVec3(Vec3 vec3) { WriteFloat(vec3.x); WriteFloat(vec3.y); WriteFloat(vec3.z); WriteFloat(vec3.w); }
        public void WriteVec3Int(Vec3i vec3) { WriteInt(vec3.X); WriteInt(vec3.Y); WriteInt(vec3.Z); }
    }

    internal static class Fnv
    {
        public const ulong Offset = 14695981039346656037UL;
        public const ulong Prime = 1099511628211UL;

        public static ulong Mix(ulong hash, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                hash ^= (value >> (i * 8)) & 0xFF;
                hash *= Prime;
            }
            return hash;
        }

        public static ulong String(ulong hash, string text)
        {
            if (text == null) return Mix(hash, 0xDEADBEEFUL);
            foreach (char ch in text)
            {
                hash ^= ch;
                hash *= Prime;
            }
            return Mix(hash, (ulong)text.Length);
        }
    }
}

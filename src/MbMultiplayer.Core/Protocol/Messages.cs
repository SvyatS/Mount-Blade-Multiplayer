using LiteNetLib.Utils;

namespace MbMultiplayer.Core.Protocol
{
    public enum MessageType : ushort
    {
        // Session (M1)
        Hello = 1,
        Welcome = 2,
        Reject = 3,
        WorldBegin = 10,
        WorldChunk = 11,
        ClientReady = 12,
    }

    public interface IMessage
    {
        MessageType Type { get; }

        void Write(NetDataWriter writer);

        void Read(NetDataReader reader);
    }

    /// <summary>Client → server, first message after connecting.</summary>
    public sealed class Hello : IMessage
    {
        public MessageType Type => MessageType.Hello;

        public int ProtocolVersion;
        public string ModVersion = "";
        public string GameVersion = "";
        public string[] Modules = new string[0];
        public string PlayerId = "";
        public string PlayerName = "";

        public void Write(NetDataWriter w)
        {
            w.Put(ProtocolVersion);
            w.Put(ModVersion);
            w.Put(GameVersion);
            w.PutArray(Modules);
            w.Put(PlayerId);
            w.Put(PlayerName);
        }

        public void Read(NetDataReader r)
        {
            ProtocolVersion = r.GetInt();
            ModVersion = r.GetString();
            GameVersion = r.GetString();
            Modules = r.GetStringArray();
            PlayerId = r.GetString();
            PlayerName = r.GetString();
        }
    }

    /// <summary>Server → client: accepted; the world follows.</summary>
    public sealed class Welcome : IMessage
    {
        public MessageType Type => MessageType.Welcome;

        public int Slot;
        public string SessionName = "";

        public void Write(NetDataWriter w)
        {
            w.Put(Slot);
            w.Put(SessionName);
        }

        public void Read(NetDataReader r)
        {
            Slot = r.GetInt();
            SessionName = r.GetString();
        }
    }

    public enum RejectReason : byte
    {
        ProtocolMismatch = 1,
        ModVersionMismatch = 2,
        GameVersionMismatch = 3,
        ModuleMismatch = 4,
        SessionFull = 5,
        DuplicatePlayer = 6,
        WorldUnavailable = 7,
    }

    /// <summary>Server → client: refused; the server disconnects right after.</summary>
    public sealed class Reject : IMessage
    {
        public MessageType Type => MessageType.Reject;

        public RejectReason Reason;
        public string Details = "";

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Reason);
            w.Put(Details);
        }

        public void Read(NetDataReader r)
        {
            Reason = (RejectReason)r.GetByte();
            Details = r.GetString();
        }
    }

    /// <summary>
    /// Server → client: a deflate-compressed world snapshot (campaign save) of TotalBytes follows in
    /// ChunkCount chunks. Crc32 covers the uncompressed bytes.
    /// </summary>
    public sealed class WorldBegin : IMessage
    {
        public MessageType Type => MessageType.WorldBegin;

        public string WorldId = "";
        public int TotalBytes;
        public int UncompressedBytes;
        public int ChunkCount;
        public uint Crc32;

        public void Write(NetDataWriter w)
        {
            w.Put(WorldId);
            w.Put(TotalBytes);
            w.Put(UncompressedBytes);
            w.Put(ChunkCount);
            w.Put(Crc32);
        }

        public void Read(NetDataReader r)
        {
            WorldId = r.GetString();
            TotalBytes = r.GetInt();
            UncompressedBytes = r.GetInt();
            ChunkCount = r.GetInt();
            Crc32 = r.GetUInt();
        }
    }

    public sealed class WorldChunk : IMessage
    {
        public MessageType Type => MessageType.WorldChunk;

        public int Index;
        public byte[] Data = new byte[0];

        public void Write(NetDataWriter w)
        {
            w.Put(Index);
            // PutBytesWithLength uses a ushort length; use an explicit int length.
            w.Put(Data.Length);
            w.Put(Data);
        }

        public void Read(NetDataReader r)
        {
            Index = r.GetInt();
            Data = new byte[r.GetInt()];
            r.GetBytes(Data, Data.Length);
        }
    }

    /// <summary>Client → server: the world is loaded, the player is in the game.</summary>
    public sealed class ClientReady : IMessage
    {
        public MessageType Type => MessageType.ClientReady;

        public void Write(NetDataWriter w) { }

        public void Read(NetDataReader r) { }
    }
}

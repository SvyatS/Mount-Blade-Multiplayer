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
        CreateCharacter = 13,

        // Replication (M2)
        ReplicationConfig = 20,
        PartySnapshot = 21,
        StateDigest = 22,
        StateBatch = 23,
        StateCheck = 24,
        CheckDetailRequest = 25,
        CheckDetail = 26,
        BehaviorCheck = 27,
        BehaviorRepairRequest = 28,

        // Player commands (M2.3)
        MoveParty = 30,
        SettlementCommand = 31,
        InventoryCommand = 32,
        CommandResult = 33,
        PartyMeeting = 34,
        RecruitCommand = 35,
        ArmyCommand = 36,
        Captivity = 37,
        EncounterOffer = 38,
        EncounterChoice = 39,
        EncounterResult = 40,
        PlayerBusy = 41,
        PartyScreenCommand = 42,
        DevelopmentCommand = 43,
        ConversationCommand = 44,
        PlayerNotice = 45,
        ClanCommand = 46,

        // Live battles (S6, M4)
        BattleBegin = 50,
        BattleSpawn = 51,
        BattleReady = 52,
        BattleStates = 53,
        BattleAgentRemoved = 54,
        BattleEnd = 55,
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

    /// <summary>
    /// Server → client: accepted. If NeedsCharacter, the client sends <see cref="CreateCharacter"/>
    /// first (a new player in this world); otherwise the world follows.
    /// </summary>
    public sealed class Welcome : IMessage
    {
        public MessageType Type => MessageType.Welcome;

        public int Slot;
        public string SessionName = "";
        public bool NeedsCharacter;

        public void Write(NetDataWriter w)
        {
            w.Put(Slot);
            w.Put(SessionName);
            w.Put(NeedsCharacter);
        }

        public void Read(NetDataReader r)
        {
            Slot = r.GetInt();
            SessionName = r.GetString();
            NeedsCharacter = r.GetBool();
        }
    }

    /// <summary>What a new player chose at character creation.</summary>
    public sealed class CharacterSpec
    {
        public string Name = "";
        public string ClanName = "";
        public string CultureId = "";
        public bool IsFemale;
        public int Age = 20;

        public void Write(NetDataWriter w)
        {
            w.Put(Name);
            w.Put(ClanName);
            w.Put(CultureId);
            w.Put(IsFemale);
            w.Put(Age);
        }

        public void Read(NetDataReader r)
        {
            Name = r.GetString();
            ClanName = r.GetString();
            CultureId = r.GetString();
            IsFemale = r.GetBool();
            Age = r.GetInt();
        }

        /// <summary>Basic sanity checks; the host additionally checks the culture exists.</summary>
        public string Validate()
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > 40) return "name must be 1-40 characters";
            if (string.IsNullOrWhiteSpace(ClanName) || ClanName.Length > 40) return "clan name must be 1-40 characters";
            if (string.IsNullOrWhiteSpace(CultureId)) return "culture is required";
            if (Age < 18 || Age > 60) return "age must be 18-60";
            return null;
        }
    }

    /// <summary>Client → server: create my hero (answer to Welcome.NeedsCharacter).</summary>
    public sealed class CreateCharacter : IMessage
    {
        public MessageType Type => MessageType.CreateCharacter;

        public CharacterSpec Spec = new CharacterSpec();

        public void Write(NetDataWriter w) => Spec.Write(w);

        public void Read(NetDataReader r) => Spec.Read(r);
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
        CharacterInvalid = 8,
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

        /// <summary>The receiving player's hero in this world (Hero.StringId).</summary>
        public string HeroId = "";

        public int TotalBytes;
        public int UncompressedBytes;
        public int ChunkCount;
        public uint Crc32;

        public void Write(NetDataWriter w)
        {
            w.Put(WorldId);
            w.Put(HeroId);
            w.Put(TotalBytes);
            w.Put(UncompressedBytes);
            w.Put(ChunkCount);
            w.Put(Crc32);
        }

        public void Read(NetDataReader r)
        {
            WorldId = r.GetString();
            HeroId = r.GetString();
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

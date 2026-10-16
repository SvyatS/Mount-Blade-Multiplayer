using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Replication
{
    /// <summary>Server → client (reliable, once after joining): parameters shared by both ends.</summary>
    public sealed class ReplicationConfig : IMessage
    {
        public MessageType Type => MessageType.ReplicationConfig;

        public float MapMinX, MapMinY, MapMaxX, MapMaxY;
        public byte SnapshotsPerSecond;

        public PositionQuantizer Quantizer => new PositionQuantizer(MapMinX, MapMinY, MapMaxX, MapMaxY);

        public void Write(NetDataWriter w)
        {
            w.Put(MapMinX);
            w.Put(MapMinY);
            w.Put(MapMaxX);
            w.Put(MapMaxY);
            w.Put(SnapshotsPerSecond);
        }

        public void Read(NetDataReader r)
        {
            MapMinX = r.GetFloat();
            MapMinY = r.GetFloat();
            MapMaxX = r.GetFloat();
            MapMaxY = r.GetFloat();
            SnapshotsPerSecond = r.GetByte();
        }
    }

    public struct PartyEntry
    {
        /// <summary>MobileParty.Id.SubId: identical on host and client because MBGUIDs are saved with the world.</summary>
        public uint PartyId;

        public ushort X, Y;
        public bool Active;
    }

    /// <summary>
    /// Server → client (unreliable, ≤ one MTU): campaign time plus positions of a subset of parties.
    /// Every entry is absolute, so lost or reordered packets never corrupt state; the planner
    /// re-sends everything periodically. Entry: varuint(id &lt;&lt; 1 | active) + 2×ushort = 5–9 bytes.
    /// </summary>
    public sealed class PartySnapshot : IMessage
    {
        public MessageType Type => MessageType.PartySnapshot;

        /// <summary>Per-client counter; with 16-bit wraparound comparison.</summary>
        public ushort Seq;

        public long CampaignTicks;
        public byte TimeMode;
        public readonly List<PartyEntry> Entries = new List<PartyEntry>();

        /// <summary>Message type (2) + Seq (2) + ticks (8) + mode (1) + count (≤3).</summary>
        public const int HeaderBytes = 16;

        public static int EntryBytes(in PartyEntry e) => WireExtensions.VarUIntSize(e.PartyId << 1) + 4;

        public void Write(NetDataWriter w)
        {
            w.Put(Seq);
            w.Put(CampaignTicks);
            w.Put(TimeMode);
            w.PutVarUInt((uint)Entries.Count);
            foreach (PartyEntry e in Entries)
            {
                w.PutVarUInt(e.PartyId << 1 | (e.Active ? 1u : 0u));
                w.Put(e.X);
                w.Put(e.Y);
            }
        }

        public void Read(NetDataReader r)
        {
            Seq = r.GetUShort();
            CampaignTicks = r.GetLong();
            TimeMode = r.GetByte();
            uint count = r.GetVarUInt();
            if (count > 4096) throw new ProtocolException("snapshot too large");
            Entries.Clear();
            for (int i = 0; i < count; i++)
            {
                uint packed = r.GetVarUInt();
                Entries.Add(new PartyEntry
                {
                    PartyId = packed >> 1,
                    Active = (packed & 1) != 0,
                    X = r.GetUShort(),
                    Y = r.GetUShort(),
                });
            }
        }

        /// <summary>True if sequence a is newer than b, tolerating 16-bit wraparound.</summary>
        public static bool IsNewer(ushort a, ushort b) => (short)(a - b) > 0;
    }

    /// <summary>
    /// Server → client (reliable, every few seconds): what the host's world contains, so the client
    /// can detect divergence. The client compares it with its own world.
    /// </summary>
    public sealed class StateDigest : IMessage
    {
        public MessageType Type => MessageType.StateDigest;

        public long CampaignTicks;
        public int PartyCount;

        /// <summary>Order-independent hash of all party ids (see <see cref="Digest"/>).</summary>
        public ulong PartySetHash;

        public void Write(NetDataWriter w)
        {
            w.Put(CampaignTicks);
            w.Put(PartyCount);
            w.Put(PartySetHash);
        }

        public void Read(NetDataReader r)
        {
            CampaignTicks = r.GetLong();
            PartyCount = r.GetInt();
            PartySetHash = r.GetULong();
        }
    }

    /// <summary>
    /// Server → client (reliable ordered): a batch of world-state operations (creates, member and
    /// container updates). The payload format is defined by the game-side replication engine;
    /// it is deflated when that pays off.
    /// </summary>
    public sealed class StateBatch : IMessage
    {
        public MessageType Type => MessageType.StateBatch;

        public uint Sequence;
        public bool Compressed;
        public int UncompressedLength;
        public byte[] Payload = new byte[0];

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put(Compressed);
            w.PutVarUInt((uint)UncompressedLength);
            w.PutVarUInt((uint)Payload.Length);
            w.Put(Payload);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            Compressed = r.GetBool();
            UncompressedLength = (int)r.GetVarUInt();
            int length = (int)r.GetVarUInt();
            if (length > 64 * 1024 * 1024 || UncompressedLength > 256 * 1024 * 1024) throw new ProtocolException("state batch too large");
            Payload = new byte[length];
            r.GetBytes(Payload, length);
        }

        /// <summary>Compresses payloads above a size where deflate reliably wins.</summary>
        public static StateBatch Create(uint sequence, byte[] payload)
        {
            if (payload.Length >= 512)
            {
                byte[] compressed = Compression.Deflate(payload);
                if (compressed.Length < payload.Length)
                {
                    return new StateBatch { Sequence = sequence, Compressed = true, UncompressedLength = payload.Length, Payload = compressed };
                }
            }
            return new StateBatch { Sequence = sequence, UncompressedLength = payload.Length, Payload = payload };
        }

        public byte[] GetPayload() => Compressed ? Compression.Inflate(Payload, UncompressedLength) : Payload;
    }

    /// <summary>
    /// Server → client (reliable ordered, after the state batches it refers to): hashes of blocks of
    /// objects (or containers) in the client's numbering. Mask bit i set = id Start+i is included
    /// (the host only includes objects whose current state has been fully sent).
    /// </summary>
    public sealed class StateCheck : IMessage
    {
        public MessageType Type => MessageType.StateCheck;

        public const int BlockSize = 32;

        public struct Block
        {
            public uint Start;
            public uint Mask;
            public ulong Hash;
        }

        public bool Containers;
        public readonly List<Block> Blocks = new List<Block>();

        public void Write(NetDataWriter w)
        {
            w.Put(Containers);
            w.PutVarUInt((uint)Blocks.Count);
            foreach (Block b in Blocks)
            {
                w.PutVarUInt(b.Start);
                w.Put(b.Mask);
                w.Put(b.Hash);
            }
        }

        public void Read(NetDataReader r)
        {
            Containers = r.GetBool();
            uint count = r.GetVarUInt();
            if (count > 100000) throw new ProtocolException("too many check blocks");
            Blocks.Clear();
            for (int i = 0; i < count; i++)
            {
                Blocks.Add(new Block { Start = r.GetVarUInt(), Mask = r.GetUInt(), Hash = r.GetULong() });
            }
        }
    }

    /// <summary>Client → server: send per-member detail for the objects of a mismatched block.</summary>
    public sealed class CheckDetailRequest : IMessage
    {
        public MessageType Type => MessageType.CheckDetailRequest;

        public bool Containers;
        public uint Start;
        public uint Mask;

        public void Write(NetDataWriter w)
        {
            w.Put(Containers);
            w.PutVarUInt(Start);
            w.Put(Mask);
        }

        public void Read(NetDataReader r)
        {
            Containers = r.GetBool();
            Start = r.GetVarUInt();
            Mask = r.GetUInt();
        }
    }

    /// <summary>
    /// Server → client: per item, the hash and a short preview of each member (objects) or element
    /// (containers), for pinpointing a desync. Diagnostic only, rare.
    /// </summary>
    public sealed class CheckDetail : IMessage
    {
        public MessageType Type => MessageType.CheckDetail;

        public sealed class Item
        {
            public uint Id;
            public bool Clean;
            public ulong[] Hashes = new ulong[0];
            public string[] Previews = new string[0];
        }

        public bool Containers;
        public readonly List<Item> Items = new List<Item>();

        public void Write(NetDataWriter w)
        {
            w.Put(Containers);
            w.PutVarUInt((uint)Items.Count);
            foreach (Item item in Items)
            {
                w.PutVarUInt(item.Id);
                w.Put(item.Clean);
                w.PutVarUInt((uint)item.Hashes.Length);
                for (int i = 0; i < item.Hashes.Length; i++)
                {
                    w.Put(item.Hashes[i]);
                    w.Put(item.Previews[i] ?? "");
                }
            }
        }

        public void Read(NetDataReader r)
        {
            Containers = r.GetBool();
            uint count = r.GetVarUInt();
            Items.Clear();
            for (int n = 0; n < count; n++)
            {
                var item = new Item { Id = r.GetVarUInt(), Clean = r.GetBool() };
                int members = (int)r.GetVarUInt();
                item.Hashes = new ulong[members];
                item.Previews = new string[members];
                for (int i = 0; i < members; i++)
                {
                    item.Hashes[i] = r.GetULong();
                    item.Previews[i] = r.GetString();
                }
                Items.Add(item);
            }
        }
    }

    /// <summary>
    /// Server → client (reliable ordered, after the state batches it refers to): per campaign behavior,
    /// a hash of its replicated SyncData records in the client's numbering, as last sent.
    /// </summary>
    public sealed class BehaviorCheck : IMessage
    {
        public MessageType Type => MessageType.BehaviorCheck;

        public const int MaxEntries = 1024;

        public struct Entry
        {
            public string BehaviorId;
            public ulong Hash;
        }

        public readonly List<Entry> Entries = new List<Entry>();

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt((uint)Entries.Count);
            foreach (Entry e in Entries)
            {
                w.Put(e.BehaviorId ?? "");
                w.Put(e.Hash);
            }
        }

        public void Read(NetDataReader r)
        {
            uint count = r.GetVarUInt();
            if (count > MaxEntries) throw new ProtocolException("too many behavior check entries");
            Entries.Clear();
            for (int i = 0; i < count; i++)
            {
                Entries.Add(new Entry { BehaviorId = r.GetString(), Hash = r.GetULong() });
            }
        }
    }

    /// <summary>Client → server: a behavior's records differ from the host's; send them all again.</summary>
    public sealed class BehaviorRepairRequest : IMessage
    {
        public MessageType Type => MessageType.BehaviorRepairRequest;

        public string BehaviorId = "";

        public void Write(NetDataWriter w) => w.Put(BehaviorId ?? "");

        public void Read(NetDataReader r) => BehaviorId = r.GetString();
    }

    public static class Digest
    {
        /// <summary>Sum of mixed ids: order-independent, and unlike XOR, duplicates do not cancel out.</summary>
        public static ulong HashIds(IEnumerable<uint> ids)
        {
            ulong sum = 0;
            foreach (uint id in ids) sum += Mix(id);
            return sum;
        }

        private static ulong Mix(ulong x)
        {
            // SplitMix64 finalizer.
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }
}

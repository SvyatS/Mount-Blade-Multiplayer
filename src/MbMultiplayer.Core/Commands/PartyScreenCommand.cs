using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>Which of the game's party screens; what is on its left side.</summary>
    public enum PartyScreenKind : byte
    {
        /// <summary>The player's own party: dismissing troops, releasing prisoners.</summary>
        Own = 0,

        /// <summary>The garrison of the player's own town or castle.</summary>
        ManageGarrison = 1,

        /// <summary>Leaving troops in the garrison of an ally.</summary>
        DonateGarrison = 2,

        /// <summary>Giving troops to an ally's party.</summary>
        DonateTroops = 3,

        /// <summary>Another party of the player's clan.</summary>
        ClanParty = 4,

        /// <summary>The dungeon of the player's own town or castle.</summary>
        ManagePrisoners = 5,

        /// <summary>Leaving prisoners in the dungeon of an ally.</summary>
        DonatePrisoners = 6,

        /// <summary>Selling prisoners to the ransom broker of a town.</summary>
        Ransom = 7,

        /// <summary>Soldiers for a new party of a hero (the target) who rides with the player; valid without moves.</summary>
        CreateParty = 8,
    }

    /// <summary>What a move in the party screen does; values are the wire format, not the game's.</summary>
    public enum PartyMoveKind : byte
    {
        /// <summary>Moves troops between the party and the other side (dismissed troops, released prisoners).</summary>
        Transfer = 1,
        Upgrade = 2,
        RecruitPrisoner = 3,

        /// <summary>Changes the troop's place in the list.</summary>
        Shift = 4,
        Sort = 5,
    }

    /// <summary>One move of the party screen (the game's PartyCommand).</summary>
    public sealed class PartyMove
    {
        public PartyMoveKind Kind;

        /// <summary>The side the troops are on: true is the player's party.</summary>
        public bool FromParty = true;
        public bool Prisoners;
        public string TroopId = "";
        public int Count;
        public int Wounded;

        /// <summary>Place in the target list, or -1 for the end.</summary>
        public int Index = -1;

        /// <summary>Which of the troop's upgrades.</summary>
        public byte UpgradeTarget;
        public sbyte SortType;
        public bool Ascending;

        /// <summary>Refused moves of this kind change only the order of the list.</summary>
        public bool OnlyOrder => Kind == PartyMoveKind.Shift || Kind == PartyMoveKind.Sort;

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put((byte)((FromParty ? 1 : 0) | (Prisoners ? 2 : 0) | (Ascending ? 4 : 0)));
            if (Kind == PartyMoveKind.Sort)
            {
                w.Put(SortType);
                return;
            }
            w.Put(TroopId);
            w.PutVarUInt((uint)Count);
            w.PutVarUInt((uint)Wounded);
            w.PutVarUInt((uint)(Index + 1));
            w.Put(UpgradeTarget);
        }

        public void Read(NetDataReader r)
        {
            Kind = (PartyMoveKind)r.GetByte();
            if (Kind < PartyMoveKind.Transfer || Kind > PartyMoveKind.Sort) throw new ProtocolException($"unknown party move {(byte)Kind}");
            byte flags = r.GetByte();
            FromParty = (flags & 1) != 0;
            Prisoners = (flags & 2) != 0;
            Ascending = (flags & 4) != 0;
            if (Kind == PartyMoveKind.Sort)
            {
                SortType = r.GetSByte();
                return;
            }
            TroopId = r.GetString();
            Count = Limited(r, "troops");
            Wounded = Limited(r, "wounded");
            Index = Limited(r, "index") - 1;
            UpgradeTarget = r.GetByte();
        }

        private static int Limited(NetDataReader r, string what)
        {
            uint value = r.GetVarUInt();
            if (value > PartyScreenCommand.MaxTroops) throw new ProtocolException($"{what} {value} in a party move");
            return (int)value;
        }

        public override string ToString() =>
            Kind == PartyMoveKind.Sort
                ? $"Sort {SortType}{(Ascending ? " ascending" : "")}"
                : $"{Kind} {Count}×{TroopId}{(Prisoners ? " (prisoners)" : "")}{(FromParty ? "" : " back")}";
    }

    /// <summary>
    /// Client → host (reliable, ordered): what the player did in the party screen, sent when it is closed
    /// with Done (M2.6b). The host replays the moves through the game's own party screen logic as that
    /// player; a <see cref="CommandResult"/> answers.
    /// </summary>
    public sealed class PartyScreenCommand : IMessage
    {
        public const int MaxMoves = 4096;
        public const int MaxTroops = 100000;

        public MessageType Type => MessageType.PartyScreenCommand;

        public uint Sequence;
        public PartyScreenKind Kind;

        /// <summary>StringId of the party, settlement or hero on the other side; "" for <see cref="PartyScreenKind.Own"/>.</summary>
        public string TargetId = "";
        public List<PartyMove> Moves = new List<PartyMove>();

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put((byte)Kind);
            w.Put(TargetId);
            w.PutVarUInt((uint)Moves.Count);
            foreach (PartyMove move in Moves) move.Write(w);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            Kind = (PartyScreenKind)r.GetByte();
            if (Kind > PartyScreenKind.CreateParty) throw new ProtocolException($"unknown party screen {(byte)Kind}");
            TargetId = r.GetString();
            uint count = r.GetVarUInt();
            if (count > MaxMoves) throw new ProtocolException($"{count} moves in one party command");
            Moves = new List<PartyMove>((int)count);
            for (int i = 0; i < count; i++)
            {
                var move = new PartyMove();
                move.Read(r);
                Moves.Add(move);
            }
        }

        public override string ToString() => $"#{Sequence} {Kind}{(TargetId.Length > 0 ? " " + TargetId : "")}, {Moves.Count} moves";
    }
}

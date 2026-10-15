using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>Which inventory screen the transfers were made in.</summary>
    public enum InventoryKind : byte
    {
        /// <summary>The party's own inventory (equip, discard); no other side.</summary>
        Party = 1,

        /// <summary>The market of the settlement the party is in (TargetId: settlement).</summary>
        SettlementTrade = 2,

        /// <summary>Trade with a party met on the map, e.g. a caravan (TargetId: that party).</summary>
        PartyTrade = 3,
    }

    /// <summary>
    /// One move in the inventory screen, as the game's TransferCommand: an item (with its modifier)
    /// between the other side's roster, the player's roster and a hero's equipment slots.
    /// Sides and equipment indices are the game's InventoryLogic.InventorySide and EquipmentIndex.
    /// </summary>
    public sealed class ItemTransfer
    {
        public int Amount;
        public sbyte FromSide;
        public sbyte ToSide;
        public string ItemId = "";

        /// <summary>ItemModifier StringId, or "" for none.</summary>
        public string ModifierId = "";

        public bool IsQuestItem;

        /// <summary>The amount carried by the element itself (the game only uses it for equipment).</summary>
        public int ElementAmount;

        public sbyte FromEquipmentIndex = -1;
        public sbyte ToEquipmentIndex = -1;

        /// <summary>CharacterObject StringId of the hero whose equipment is involved, or "".</summary>
        public string CharacterId = "";

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt((uint)Amount);
            w.Put(FromSide);
            w.Put(ToSide);
            w.Put(ItemId);
            w.Put(ModifierId);
            w.Put(IsQuestItem);
            w.PutVarUInt((uint)ElementAmount);
            w.Put(FromEquipmentIndex);
            w.Put(ToEquipmentIndex);
            w.Put(CharacterId);
        }

        public void Read(NetDataReader r)
        {
            Amount = (int)r.GetVarUInt();
            FromSide = r.GetSByte();
            ToSide = r.GetSByte();
            ItemId = r.GetString();
            ModifierId = r.GetString();
            IsQuestItem = r.GetBool();
            ElementAmount = (int)r.GetVarUInt();
            FromEquipmentIndex = r.GetSByte();
            ToEquipmentIndex = r.GetSByte();
            CharacterId = r.GetString();
        }

        public override string ToString() =>
            $"{Amount}×{ItemId}{(ModifierId.Length > 0 ? "+" + ModifierId : "")} {FromSide}->{ToSide}" +
            (FromEquipmentIndex >= 0 || ToEquipmentIndex >= 0 ? $" slots {FromEquipmentIndex}->{ToEquipmentIndex} of {CharacterId}" : "");
    }

    /// <summary>
    /// Client → host (reliable, ordered): what the player did in an inventory screen, sent when the
    /// screen is closed with Done. The host replays the transfers through the game's own inventory
    /// logic as that player, so prices, checks and payment are the game's; the result reaches the
    /// client through replication, and an <see cref="InventoryResult"/> says whether it was applied.
    /// </summary>
    public sealed class InventoryCommand : IMessage
    {
        public const int MaxTransfers = 4096;

        public MessageType Type => MessageType.InventoryCommand;

        /// <summary>Client-chosen number echoed in the result.</summary>
        public uint Sequence;

        public InventoryKind Kind;

        /// <summary>StringId of the settlement or party on the other side; "" for <see cref="InventoryKind.Party"/>.</summary>
        public string TargetId = "";

        /// <summary>The player accepted a trader who cannot pay the full price.</summary>
        public bool AcceptTraderOffer;

        /// <summary>For diagnostics: the gold the client's screen expected the player to pay (negative: receive).</summary>
        public int ClientTotal;

        public List<ItemTransfer> Transfers = new List<ItemTransfer>();

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put((byte)Kind);
            w.Put(TargetId);
            w.Put(AcceptTraderOffer);
            w.Put(ClientTotal);
            w.PutVarUInt((uint)Transfers.Count);
            foreach (ItemTransfer t in Transfers) t.Write(w);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            Kind = (InventoryKind)r.GetByte();
            if (Kind < InventoryKind.Party || Kind > InventoryKind.PartyTrade) throw new ProtocolException($"unknown inventory kind {(byte)Kind}");
            TargetId = r.GetString();
            AcceptTraderOffer = r.GetBool();
            ClientTotal = r.GetInt();
            uint count = r.GetVarUInt();
            if (count > MaxTransfers) throw new ProtocolException($"{count} transfers in one inventory command");
            Transfers = new List<ItemTransfer>((int)count);
            for (int i = 0; i < count; i++)
            {
                var t = new ItemTransfer();
                t.Read(r);
                Transfers.Add(t);
            }
        }

        public override string ToString() =>
            $"#{Sequence} {Kind}{(TargetId.Length > 0 ? " " + TargetId : "")}: {Transfers.Count} transfers, client total {ClientTotal}";
    }

    /// <summary>Host → client: whether an <see cref="InventoryCommand"/> was applied.</summary>
    public sealed class InventoryResult : IMessage
    {
        public MessageType Type => MessageType.InventoryResult;

        public uint Sequence;
        public bool Applied;

        /// <summary>Gold the player paid (negative: received), as the host computed it.</summary>
        public int Total;

        /// <summary>Why the command was refused; "" when applied.</summary>
        public string Error = "";

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put(Applied);
            w.Put(Total);
            w.Put(Error);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            Applied = r.GetBool();
            Total = r.GetInt();
            Error = r.GetString();
        }

        public override string ToString() => Applied ? $"#{Sequence} applied, total {Total}" : $"#{Sequence} refused: {Error}";
    }
}

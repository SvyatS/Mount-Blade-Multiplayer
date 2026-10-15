using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    public enum SettlementCommandKind : byte
    {
        /// <summary>Leave the settlement the player's party is in.</summary>
        Leave = 1,
    }

    /// <summary>
    /// Client → host (reliable, ordered): what the player chose in a settlement's menu that changes
    /// the world. The host checks it and applies it to the player's party.
    /// </summary>
    public sealed class SettlementCommand : IMessage
    {
        public MessageType Type => MessageType.SettlementCommand;

        public SettlementCommandKind Kind;

        /// <summary>StringId of the settlement the client believes its party is in.</summary>
        public string SettlementId = "";

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(SettlementId);
        }

        public void Read(NetDataReader r)
        {
            Kind = (SettlementCommandKind)r.GetByte();
            if (Kind != SettlementCommandKind.Leave) throw new ProtocolException($"unknown settlement command {(byte)Kind}");
            SettlementId = r.GetString();
        }

        public override string ToString() => $"{Kind} {SettlementId}";
    }
}

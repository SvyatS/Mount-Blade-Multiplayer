using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    public enum CaptivityKind : byte
    {
        /// <summary>Host → client: the captors offer to free the player for this much gold.</summary>
        Offer = 1,

        /// <summary>Client → host: the player pays the offered ransom.</summary>
        Accept = 2,
    }

    /// <summary>
    /// Ransom of a captured player (R21). Captivity itself needs no message: the client sees through
    /// replication that its hero is a prisoner, and that it is free again.
    /// </summary>
    public sealed class CaptivityMessage : IMessage
    {
        public MessageType Type => MessageType.Captivity;

        public CaptivityKind Kind;
        public int Gold;

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(Gold);
        }

        public void Read(NetDataReader r)
        {
            Kind = (CaptivityKind)r.GetByte();
            if (Kind < CaptivityKind.Offer || Kind > CaptivityKind.Accept) throw new ProtocolException($"unknown captivity kind {(byte)Kind}");
            Gold = r.GetInt();
        }

        public override string ToString() => $"{Kind} {Gold}";
    }
}

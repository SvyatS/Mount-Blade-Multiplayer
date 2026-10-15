using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    public enum MeetingKind : byte
    {
        /// <summary>Host → client: the player's party has met this party; talk to it.</summary>
        Begin = 1,

        /// <summary>Client → host: the conversation is over. Host → client: the meeting was ended by the host.</summary>
        End = 2,
    }

    /// <summary>
    /// A peaceful meeting of a remote player's party with another party on the map (M2.5b2): the
    /// host holds both parties while the client talks to the other party's leader.
    /// </summary>
    public sealed class PartyMeeting : IMessage
    {
        public MessageType Type => MessageType.PartyMeeting;

        public MeetingKind Kind;

        /// <summary>StringId of the other party.</summary>
        public string PartyId = "";

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(PartyId);
        }

        public void Read(NetDataReader r)
        {
            Kind = (MeetingKind)r.GetByte();
            if (Kind != MeetingKind.Begin && Kind != MeetingKind.End) throw new ProtocolException($"unknown meeting kind {(byte)Kind}");
            PartyId = r.GetString();
        }

        public override string ToString() => $"{Kind} {PartyId}";
    }
}

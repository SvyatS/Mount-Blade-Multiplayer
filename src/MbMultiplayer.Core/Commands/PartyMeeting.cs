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

        /// <summary>Host → client: the party stopped at the gate of this town or castle (no full access).</summary>
        Gate = 3,
    }

    /// <summary>
    /// Encounters on the map that are not settlement visits (M2.5b2, M2.5d): a peaceful meeting of a
    /// remote player's party with another party, during which the host holds both parties while the
    /// client talks to the other party's leader; and a stop at a settlement's gate.
    /// </summary>
    public sealed class PartyMeeting : IMessage
    {
        public MessageType Type => MessageType.PartyMeeting;

        public MeetingKind Kind;

        /// <summary>StringId of the other party (Begin, End) or of the settlement (Gate).</summary>
        public string TargetId = "";

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(TargetId);
        }

        public void Read(NetDataReader r)
        {
            Kind = (MeetingKind)r.GetByte();
            if (Kind < MeetingKind.Begin || Kind > MeetingKind.Gate) throw new ProtocolException($"unknown meeting kind {(byte)Kind}");
            TargetId = r.GetString();
        }

        public override string ToString() => $"{Kind} {TargetId}";
    }
}

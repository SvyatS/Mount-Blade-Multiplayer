using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>
    /// Client → host (reliable, ordered): a line that changes the world was reached in the player's
    /// conversation, on the map with a party the host holds for them or in a settlement (M2.6a). The host checks that the line can be
    /// said and runs its consequence; a <see cref="CommandResult"/> answers.
    /// </summary>
    public sealed class ConversationCommand : IMessage
    {
        public MessageType Type => MessageType.ConversationCommand;

        public uint Sequence;

        /// <summary>
        /// The party met on the map: a line that comes after the meeting is over must not reach the next
        /// one. Empty in a settlement.
        /// </summary>
        public string PartyId = "";

        /// <summary>The hero talked to.</summary>
        public string HeroId = "";

        /// <summary>The game's id of the dialogue line.</summary>
        public string LineId = "";

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put(PartyId);
            w.Put(HeroId);
            w.Put(LineId);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            PartyId = r.GetString();
            HeroId = r.GetString();
            LineId = r.GetString();
        }

        public override string ToString() => $"#{Sequence} {LineId} to {HeroId}{(PartyId.Length > 0 ? " of " + PartyId : "")}";
    }
}

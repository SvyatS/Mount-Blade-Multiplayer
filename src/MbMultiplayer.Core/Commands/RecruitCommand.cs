using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>One volunteer: slot <see cref="Index"/> of a notable's volunteers, holding a troop of this type.</summary>
    public sealed class Volunteer
    {
        public string NotableId = "";
        public byte Index;

        /// <summary>The troop the client saw in that slot (the slot may have changed on the host since).</summary>
        public string TroopId = "";

        public override string ToString() => $"{TroopId} from {NotableId}[{Index}]";
    }

    /// <summary>
    /// Client → host (reliable, ordered): the volunteers the player hired in the recruitment screen of
    /// the settlement the party is in (M2.5c). The host checks every slot as the screen does and hires
    /// them as that player; a <see cref="CommandResult"/> answers.
    /// </summary>
    public sealed class RecruitCommand : IMessage
    {
        public const int MaxVolunteers = 256;

        public MessageType Type => MessageType.RecruitCommand;

        public uint Sequence;
        public string SettlementId = "";
        public List<Volunteer> Volunteers = new List<Volunteer>();

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put(SettlementId);
            w.PutVarUInt((uint)Volunteers.Count);
            foreach (Volunteer v in Volunteers)
            {
                w.Put(v.NotableId);
                w.Put(v.Index);
                w.Put(v.TroopId);
            }
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            SettlementId = r.GetString();
            uint count = r.GetVarUInt();
            if (count > MaxVolunteers) throw new ProtocolException($"{count} volunteers in one command");
            Volunteers = new List<Volunteer>((int)count);
            for (int i = 0; i < count; i++)
            {
                Volunteers.Add(new Volunteer { NotableId = r.GetString(), Index = r.GetByte(), TroopId = r.GetString() });
            }
        }

        public override string ToString() => $"#{Sequence} in {SettlementId}: {string.Join(", ", Volunteers)}";
    }
}

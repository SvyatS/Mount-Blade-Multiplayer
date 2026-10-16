using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>
    /// Client → host (reliable, ordered): what the player confirmed in the army management screen
    /// (M2.1b). The screen's Done creates the army if there is none, calls the parties in its cart,
    /// boosts cohesion and releases the parties taken out — or disbands the army when the player's
    /// own party is taken out. The host repeats exactly that as the player; a <see cref="CommandResult"/>
    /// answers (Total = influence spent).
    /// </summary>
    public sealed class ArmyCommand : IMessage
    {
        public const int MaxParties = 256;

        public MessageType Type => MessageType.ArmyCommand;

        public uint Sequence;

        /// <summary>Parties in the cart besides the player's own (those already in the army stay).</summary>
        public List<string> CallPartyIds = new List<string>();

        /// <summary>Parties taken out of the army.</summary>
        public List<string> ReleasePartyIds = new List<string>();

        /// <summary>The player's own party was taken out: the army is disbanded.</summary>
        public bool Disband;

        /// <summary>How many cohesion boosts (+10 each) the player bought.</summary>
        public byte CohesionBoosts;

        /// <summary>Influence the screen showed as the total cost (diagnostics; the host computes its own).</summary>
        public int ShownCost;

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            WriteIds(w, CallPartyIds);
            WriteIds(w, ReleasePartyIds);
            w.Put(Disband);
            w.Put(CohesionBoosts);
            w.Put(ShownCost);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            CallPartyIds = ReadIds(r);
            ReleasePartyIds = ReadIds(r);
            Disband = r.GetBool();
            CohesionBoosts = r.GetByte();
            ShownCost = r.GetInt();
        }

        private static void WriteIds(NetDataWriter w, List<string> ids)
        {
            w.PutVarUInt((uint)ids.Count);
            foreach (string id in ids) w.Put(id);
        }

        private static List<string> ReadIds(NetDataReader r)
        {
            uint count = r.GetVarUInt();
            if (count > MaxParties) throw new ProtocolException($"{count} parties in one army command");
            var ids = new List<string>((int)count);
            for (int i = 0; i < count; i++) ids.Add(r.GetString());
            return ids;
        }

        public override string ToString() =>
            $"#{Sequence}: call [{string.Join(", ", CallPartyIds)}], release [{string.Join(", ", ReleasePartyIds)}]" +
            $"{(Disband ? ", disband" : "")}{(CohesionBoosts > 0 ? $", {CohesionBoosts} boost(s)" : "")}, shown cost {ShownCost}";
    }
}

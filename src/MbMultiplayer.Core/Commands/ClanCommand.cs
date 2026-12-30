using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>What the player ordered in the clan screen; the fields each order uses are named here.</summary>
    public enum ClanOrder : byte
    {
        /// <summary>HeroId ("" for nobody) gets the role Value in the party TargetId.</summary>
        AssignRole = 1,

        /// <summary>HeroId, who is not in the player's party, forms a new party.</summary>
        CreateParty = 2,

        /// <summary>HeroId takes over the party TargetId.</summary>
        ChangeLeader = 3,

        /// <summary>The party TargetId is disbanded.</summary>
        DisbandParty = 4,

        /// <summary>The party TargetId may cost Value a day.</summary>
        WageLimit = 5,

        /// <summary>HeroId ("" for nobody) governs the settlement TargetId.</summary>
        AssignGovernor = 6,

        /// <summary>HeroId goes to the settlement TargetId.</summary>
        SendToSettlement = 7,

        /// <summary>HeroId returns to the player's party.</summary>
        Recall = 8,

        /// <summary>The clan is called Text.</summary>
        RenameClan = 9,

        /// <summary>HeroId is called Text.</summary>
        RenameHero = 10,

        /// <summary>What the party of HeroId may do on its own: Value is <see cref="ClanCommand.PartyOption"/>.</summary>
        PartyOption = 11,
    }

    /// <summary>
    /// Client → host (reliable, ordered): one order of the clan screen (M2.6d, M2.6e). The host checks it as the
    /// screen does and carries it out with the game's own actions; a <see cref="CommandResult"/> answers.
    /// </summary>
    public sealed class ClanCommand : IMessage
    {
        public const int MaxText = 100;

        public MessageType Type => MessageType.ClanCommand;

        public uint Sequence;
        public ClanOrder Order;
        public string HeroId = "";

        /// <summary>StringId of a party or settlement.</summary>
        public string TargetId = "";
        public int Value;
        public string Text = "";

        /// <summary>Joining armies (0), raiding (1), leaving troops in garrisons (2), having ships (3).</summary>
        public const int PartyOptions = 4;

        public static int PartyOption(int option, bool allowed) => option * 2 + (allowed ? 1 : 0);

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.Put((byte)Order);
            w.Put(HeroId);
            w.Put(TargetId);
            w.Put(Value);
            w.Put(Text);
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            Order = (ClanOrder)r.GetByte();
            if (Order < ClanOrder.AssignRole || Order > ClanOrder.PartyOption) throw new ProtocolException($"unknown clan order {(byte)Order}");
            HeroId = r.GetString();
            TargetId = r.GetString();
            Value = r.GetInt();
            Text = r.GetString();
            if (Text.Length > MaxText) throw new ProtocolException($"a name of {Text.Length} characters");
        }

        public override string ToString() =>
            $"#{Sequence} {Order}{(HeroId.Length > 0 ? " " + HeroId : "")}{(TargetId.Length > 0 ? " @" + TargetId : "")}{(Value != 0 ? " " + Value : "")}{(Text.Length > 0 ? $" \"{Text}\"" : "")}";
    }
}

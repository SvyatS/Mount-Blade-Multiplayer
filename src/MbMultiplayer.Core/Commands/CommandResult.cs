using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>
    /// Host → client: whether a numbered command (<see cref="InventoryCommand"/>, <see cref="PartyScreenCommand"/>...)
    /// was applied. Its effects reach the client through replication.
    /// </summary>
    public sealed class CommandResult : IMessage
    {
        public MessageType Type => MessageType.CommandResult;

        /// <summary>The type of the command answered.</summary>
        public MessageType For;

        public uint Sequence;
        public bool Applied;

        /// <summary>Gold the player paid (negative: received), as the host computed it.</summary>
        public int Total;

        /// <summary>How many parts of the command were applied (e.g. troops hired).</summary>
        public int Count;

        /// <summary>Why the command was refused; when applied, what was left out ("" if nothing).</summary>
        public string Error = "";

        public void Write(NetDataWriter w)
        {
            w.Put((ushort)For);
            w.PutVarUInt(Sequence);
            w.Put(Applied);
            w.Put(Total);
            w.PutVarUInt((uint)Count);
            w.Put(Error);
        }

        public void Read(NetDataReader r)
        {
            For = (MessageType)r.GetUShort();
            Sequence = r.GetVarUInt();
            Applied = r.GetBool();
            Total = r.GetInt();
            Count = (int)r.GetVarUInt();
            Error = r.GetString();
        }

        public override string ToString() =>
            $"{For} #{Sequence} " + (Applied ? $"applied ×{Count}, total {Total}{(Error.Length > 0 ? "; " + Error : "")}" : $"refused: {Error}");
    }
}

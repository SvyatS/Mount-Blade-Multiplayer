using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>
    /// Host → client (reliable, ordered): a message the game showed to "the player" while it ran as this
    /// player (M2.6): money paid, a companion joined, relations changed. The text is in the host's language.
    /// </summary>
    public sealed class PlayerNotice : IMessage
    {
        public const int MaxText = 1000;

        public MessageType Type => MessageType.PlayerNotice;

        /// <summary>In the middle of the screen; otherwise a line in the message log.</summary>
        public bool Quick;

        /// <summary>The colour of a line, 0xAARRGGBB.</summary>
        public uint Color = 0xFFFFFFFF;

        public string Text = "";

        public void Write(NetDataWriter w)
        {
            w.Put(Quick);
            w.Put(Color);
            w.Put(Text.Length > MaxText ? Text.Substring(0, MaxText) : Text);
        }

        public void Read(NetDataReader r)
        {
            Quick = r.GetBool();
            Color = r.GetUInt();
            Text = r.GetString();
        }

        public override string ToString() => (Quick ? "quick: " : "") + Text;
    }
}

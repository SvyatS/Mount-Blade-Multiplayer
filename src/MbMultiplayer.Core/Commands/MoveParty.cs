using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>The movement orders the map UI gives the main party (MobileParty.SetMove*).</summary>
    public enum MoveKind : byte
    {
        Hold = 0,
        GoToPoint = 1,
        GoToSettlement = 2,
        EngageParty = 3,
        EscortParty = 4,
        GoAroundParty = 5,
    }

    /// <summary>
    /// Client → host (reliable, ordered): move my party. The host checks the order and applies it to
    /// the player's own party; the result reaches the client through replication like any change.
    /// </summary>
    public sealed class MoveParty : IMessage
    {
        public MessageType Type => MessageType.MoveParty;

        public MoveKind Kind;

        /// <summary>GoToPoint: the target on the campaign map.</summary>
        public float X, Y;
        public bool OnLand = true;

        /// <summary>StringId of the target settlement or party.</summary>
        public string TargetId = "";

        /// <summary>MobileParty.NavigationType.</summary>
        public byte Navigation;

        public bool TargetPort;

        /// <summary>MobileParty.ForceAiNoPathMode: keyboard movement goes straight, without path finding.</summary>
        public bool NoPath;

        public bool HasPoint => Kind == MoveKind.GoToPoint;

        public bool HasTarget => Kind != MoveKind.Hold && Kind != MoveKind.GoToPoint;

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put((byte)((OnLand ? 1 : 0) | (TargetPort ? 2 : 0) | (NoPath ? 4 : 0)));
            w.Put(Navigation);
            if (HasPoint)
            {
                w.Put(X);
                w.Put(Y);
            }
            if (HasTarget) w.Put(TargetId);
        }

        public void Read(NetDataReader r)
        {
            Kind = (MoveKind)r.GetByte();
            if (Kind > MoveKind.GoAroundParty) throw new ProtocolException($"unknown move kind {(byte)Kind}");
            byte flags = r.GetByte();
            OnLand = (flags & 1) != 0;
            TargetPort = (flags & 2) != 0;
            NoPath = (flags & 4) != 0;
            Navigation = r.GetByte();
            if (HasPoint)
            {
                X = r.GetFloat();
                Y = r.GetFloat();
            }
            TargetId = HasTarget ? r.GetString() : "";
        }

        public override string ToString() =>
            Kind == MoveKind.GoToPoint ? $"{Kind} ({X:F2}, {Y:F2}){(NoPath ? " no-path" : "")}"
            : HasTarget ? $"{Kind} {TargetId}{(TargetPort ? " (port)" : "")}"
            : Kind.ToString();
    }
}

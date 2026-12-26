using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>
    /// Host → client: the player's party and a hostile party have met; the host holds both until the
    /// player answers with an <see cref="EncounterChoice"/>.
    /// </summary>
    public sealed class EncounterOffer : IMessage
    {
        public MessageType Type => MessageType.EncounterOffer;

        public string EnemyId = "";

        /// <summary>The player caught the enemy (and may simply leave), not the other way round.</summary>
        public bool PlayerAttacks;

        /// <summary>The party has someone able to fight.</summary>
        public bool CanFight;

        /// <summary>Soldiers lost by getting away; negative: getting away is impossible.</summary>
        public int RetreatCost;

        /// <summary>Real seconds until the host decides for the player.</summary>
        public ushort Seconds;

        public void Write(NetDataWriter w)
        {
            w.Put(EnemyId);
            w.Put(PlayerAttacks);
            w.Put(CanFight);
            w.Put(RetreatCost);
            w.Put(Seconds);
        }

        public void Read(NetDataReader r)
        {
            EnemyId = r.GetString();
            PlayerAttacks = r.GetBool();
            CanFight = r.GetBool();
            RetreatCost = r.GetInt();
            Seconds = r.GetUShort();
        }

        public override string ToString() =>
            $"{(PlayerAttacks ? "caught" : "caught by")} {EnemyId}{(CanFight ? "" : ", cannot fight")}, retreat costs {RetreatCost}";
    }

    public enum EncounterAction : byte
    {
        /// <summary>The troops fight without the player: the host simulates the battle (R11).</summary>
        SendTroops = 1,

        /// <summary>Leave (as the attacker) or get away at the offered cost.</summary>
        Retreat = 2,

        Surrender = 3,
    }

    /// <summary>Client → host: the answer to an <see cref="EncounterOffer"/>.</summary>
    public sealed class EncounterChoice : IMessage
    {
        public MessageType Type => MessageType.EncounterChoice;

        public string EnemyId = "";
        public EncounterAction Action;

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Action);
            w.Put(EnemyId);
        }

        public void Read(NetDataReader r)
        {
            Action = (EncounterAction)r.GetByte();
            if (Action < EncounterAction.SendTroops || Action > EncounterAction.Surrender) throw new ProtocolException($"unknown encounter action {(byte)Action}");
            EnemyId = r.GetString();
        }

        public override string ToString() => $"{Action} {EnemyId}";
    }

    public enum EncounterOutcome : byte
    {
        /// <summary>The encounter is over without a battle.</summary>
        NoBattle = 1,

        Won = 2,
        Lost = 3,

        /// <summary>The battle ended without a winner.</summary>
        Undecided = 4,
    }

    /// <summary>
    /// Host → client: the encounter is over and what it brought. The changes themselves arrive through
    /// replication; this is what the player is told.
    /// </summary>
    public sealed class EncounterResult : IMessage
    {
        public MessageType Type => MessageType.EncounterResult;

        public EncounterOutcome Outcome;
        public string EnemyName = "";
        public int Died, Wounded, Prisoners, Items, Gold;
        public float Renown;

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Outcome);
            w.Put(EnemyName);
            w.Put(Died);
            w.Put(Wounded);
            w.Put(Prisoners);
            w.Put(Items);
            w.Put(Gold);
            w.Put(Renown);
        }

        public void Read(NetDataReader r)
        {
            Outcome = (EncounterOutcome)r.GetByte();
            if (Outcome < EncounterOutcome.NoBattle || Outcome > EncounterOutcome.Undecided) throw new ProtocolException($"unknown encounter outcome {(byte)Outcome}");
            EnemyName = r.GetString();
            Died = r.GetInt();
            Wounded = r.GetInt();
            Prisoners = r.GetInt();
            Items = r.GetInt();
            Gold = r.GetInt();
            Renown = r.GetFloat();
        }

        public override string ToString() =>
            $"{Outcome} against {EnemyName}: {Died} died, {Wounded} wounded; {Prisoners} prisoners, {Items} items, {Gold} gold, {Renown:F1} renown";
    }

    /// <summary>
    /// Client → host: the player is in a menu, a conversation or a full screen, or back on the map.
    /// Nobody attacks a busy player (R9): in single player the world would stand still.
    /// </summary>
    public sealed class PlayerBusy : IMessage
    {
        public MessageType Type => MessageType.PlayerBusy;

        public bool Busy;

        public void Write(NetDataWriter w) => w.Put(Busy);

        public void Read(NetDataReader r) => Busy = r.GetBool();

        public override string ToString() => Busy ? "busy" : "on the map";
    }
}

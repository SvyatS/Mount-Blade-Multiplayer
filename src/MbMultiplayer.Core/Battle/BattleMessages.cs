using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Battle
{
    /// <summary>A message of a live battle, between its Battle Host and the other participants.</summary>
    public interface IBattleMessage : IMessage
    {
    }

    /// <summary>Battle Host → participants: open this scene and expect this many agents.</summary>
    public sealed class BattleBegin : IBattleMessage
    {
        public MessageType Type => MessageType.BattleBegin;
        /// <summary>Tells this battle's unreliable messages from late ones of the battle before it.</summary>
        public byte Battle;
        public string Scene = "";
        public int Agents;

        public void Write(NetDataWriter w)
        {
            w.Put(Battle);
            w.Put(Scene);
            w.Put(Agents);
        }

        public void Read(NetDataReader r)
        {
            Battle = r.GetByte();
            Scene = r.GetString();
            Agents = r.GetInt();
        }
    }

    public struct AgentSpawn
    {
        public ushort Id;
        /// <summary>Id of the mount spawned with the agent, 0 if none.</summary>
        public ushort MountId;
        public string Troop;
        public byte Side;
        /// <summary>Equipment and looks are random by this seed, so both games make the same soldier.</summary>
        public int Seed;
        public float X, Y, Z, Yaw;
    }

    /// <summary>Battle Host → participants: agents that entered the battle.</summary>
    public sealed class BattleSpawn : IBattleMessage
    {
        public MessageType Type => MessageType.BattleSpawn;
        public readonly List<AgentSpawn> Agents = new List<AgentSpawn>();

        public void Write(NetDataWriter w)
        {
            w.Put((ushort)Agents.Count);
            foreach (AgentSpawn a in Agents)
            {
                w.Put(a.Id);
                w.Put(a.MountId);
                w.Put(a.Troop);
                w.Put(a.Side);
                w.Put(a.Seed);
                w.Put(a.X);
                w.Put(a.Y);
                w.Put(a.Z);
                w.Put(a.Yaw);
            }
        }

        public void Read(NetDataReader r)
        {
            int count = r.GetUShort();
            for (int i = 0; i < count; i++)
            {
                Agents.Add(new AgentSpawn
                {
                    Id = r.GetUShort(), MountId = r.GetUShort(), Troop = r.GetString(), Side = r.GetByte(), Seed = r.GetInt(),
                    X = r.GetFloat(), Y = r.GetFloat(), Z = r.GetFloat(), Yaw = r.GetFloat(),
                });
            }
        }
    }

    /// <summary>Participant → Battle Host: the scene is loaded and all agents are in it.</summary>
    public sealed class BattleReady : IBattleMessage
    {
        public MessageType Type => MessageType.BattleReady;
        public int Agents;

        public void Write(NetDataWriter w) => w.Put(Agents);

        public void Read(NetDataReader r) => Agents = r.GetInt();
    }

    /// <summary>
    /// Battle Host → participants, unreliable: states of some agents at one moment. One message fits
    /// one datagram; a lost one is made up for by the next.
    /// </summary>
    public sealed class BattleStates : IBattleMessage
    {
        /// <summary>LiteNetLib does not fragment unreliable packets and allows 1023 bytes until it has probed the MTU.</summary>
        public const int MaxPayload = 1000;

        public MessageType Type => MessageType.BattleStates;
        /// <summary>The number given in BattleBegin.</summary>
        public byte Battle;
        public uint Tick;
        public byte[] Payload = new byte[0];

        public void Write(NetDataWriter w)
        {
            w.Put(Battle);
            w.Put(Tick);
            w.Put(Payload);
        }

        public void Read(NetDataReader r)
        {
            Battle = r.GetByte();
            Tick = r.GetUInt();
            Payload = r.GetRemainingBytes();
        }

        public IEnumerable<AgentState> States()
        {
            var r = new NetDataReader(Payload);
            while (r.AvailableBytes > 0) yield return AgentState.Read(r);
        }
    }

    /// <summary>Battle Host → participants, reliable: an agent left the fight.</summary>
    public sealed class BattleAgentRemoved : IBattleMessage
    {
        public MessageType Type => MessageType.BattleAgentRemoved;
        public ushort Id;
        public bool Killed;

        public void Write(NetDataWriter w)
        {
            w.Put(Id);
            w.Put(Killed);
        }

        public void Read(NetDataReader r)
        {
            Id = r.GetUShort();
            Killed = r.GetBool();
        }
    }

    /// <summary>Battle Host → participants: the battle is over.</summary>
    public sealed class BattleEnd : IBattleMessage
    {
        public MessageType Type => MessageType.BattleEnd;
        public int Alive;

        public void Write(NetDataWriter w) => w.Put(Alive);

        public void Read(NetDataReader r) => Alive = r.GetInt();
    }
}

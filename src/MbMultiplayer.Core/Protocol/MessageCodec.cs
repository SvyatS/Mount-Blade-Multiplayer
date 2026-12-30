using LiteNetLib.Utils;
using System;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Protocol
{
    public sealed class ProtocolException : Exception
    {
        public ProtocolException(string message) : base(message) { }
    }

    /// <summary>
    /// Wire format: [ushort MessageType][payload]. Factories are registered per type, so later
    /// milestones add their messages with <see cref="Register"/>.
    /// </summary>
    public static class MessageCodec
    {
        private static readonly Dictionary<MessageType, Func<IMessage>> Factories = new Dictionary<MessageType, Func<IMessage>>
        {
            [MessageType.Hello] = () => new Hello(),
            [MessageType.Welcome] = () => new Welcome(),
            [MessageType.Reject] = () => new Reject(),
            [MessageType.WorldBegin] = () => new WorldBegin(),
            [MessageType.WorldChunk] = () => new WorldChunk(),
            [MessageType.ClientReady] = () => new ClientReady(),
            [MessageType.CreateCharacter] = () => new CreateCharacter(),
            [MessageType.ReplicationConfig] = () => new Replication.ReplicationConfig(),
            [MessageType.PartySnapshot] = () => new Replication.PartySnapshot(),
            [MessageType.StateDigest] = () => new Replication.StateDigest(),
            [MessageType.StateBatch] = () => new Replication.StateBatch(),
            [MessageType.StateCheck] = () => new Replication.StateCheck(),
            [MessageType.CheckDetailRequest] = () => new Replication.CheckDetailRequest(),
            [MessageType.CheckDetail] = () => new Replication.CheckDetail(),
            [MessageType.BehaviorCheck] = () => new Replication.BehaviorCheck(),
            [MessageType.BehaviorRepairRequest] = () => new Replication.BehaviorRepairRequest(),
            [MessageType.MoveParty] = () => new Commands.MoveParty(),
            [MessageType.SettlementCommand] = () => new Commands.SettlementCommand(),
            [MessageType.InventoryCommand] = () => new Commands.InventoryCommand(),
            [MessageType.CommandResult] = () => new Commands.CommandResult(),
            [MessageType.PartyMeeting] = () => new Commands.PartyMeeting(),
            [MessageType.Captivity] = () => new Commands.CaptivityMessage(),
            [MessageType.EncounterOffer] = () => new Commands.EncounterOffer(),
            [MessageType.EncounterChoice] = () => new Commands.EncounterChoice(),
            [MessageType.EncounterResult] = () => new Commands.EncounterResult(),
            [MessageType.PlayerBusy] = () => new Commands.PlayerBusy(),
            [MessageType.PartyScreenCommand] = () => new Commands.PartyScreenCommand(),
            [MessageType.DevelopmentCommand] = () => new Commands.DevelopmentCommand(),
            [MessageType.ClanCommand] = () => new Commands.ClanCommand(),
            [MessageType.ConversationCommand] = () => new Commands.ConversationCommand(),
            [MessageType.PlayerNotice] = () => new Commands.PlayerNotice(),
            [MessageType.RecruitCommand] = () => new Commands.RecruitCommand(),
            [MessageType.ArmyCommand] = () => new Commands.ArmyCommand(),
            [MessageType.BattleBegin] = () => new Battle.BattleBegin(),
            [MessageType.BattleSpawn] = () => new Battle.BattleSpawn(),
            [MessageType.BattleReady] = () => new Battle.BattleReady(),
            [MessageType.BattleStates] = () => new Battle.BattleStates(),
            [MessageType.BattleAgentRemoved] = () => new Battle.BattleAgentRemoved(),
            [MessageType.BattleEnd] = () => new Battle.BattleEnd(),
        };

        public static void Register(MessageType type, Func<IMessage> factory)
        {
            lock (Factories)
            {
                Factories[type] = factory;
            }
        }

        public static NetDataWriter Encode(IMessage message)
        {
            var writer = new NetDataWriter();
            writer.Put((ushort)message.Type);
            message.Write(writer);
            return writer;
        }

        public static IMessage Decode(NetDataReader reader)
        {
            var type = (MessageType)reader.GetUShort();
            Func<IMessage> factory;
            lock (Factories)
            {
                if (!Factories.TryGetValue(type, out factory))
                {
                    throw new ProtocolException($"Unknown message type {(ushort)type}");
                }
            }
            IMessage message = factory();
            message.Read(reader);
            return message;
        }
    }
}

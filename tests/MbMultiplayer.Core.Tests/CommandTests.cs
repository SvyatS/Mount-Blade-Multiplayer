using LiteNetLib.Utils;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using Xunit;

namespace MbMultiplayer.Core.Tests
{
    public sealed class CommandTests
    {
        private static MoveParty RoundTrip(MoveParty command) =>
            (MoveParty)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(command)));

        [Fact]
        public void Point_order_round_trips()
        {
            var sent = new MoveParty { Kind = MoveKind.GoToPoint, X = 123.25f, Y = -4.5f, OnLand = false, Navigation = 1, NoPath = true };
            MoveParty got = RoundTrip(sent);
            Assert.Equal(MoveKind.GoToPoint, got.Kind);
            Assert.Equal(sent.X, got.X);
            Assert.Equal(sent.Y, got.Y);
            Assert.False(got.OnLand);
            Assert.True(got.NoPath);
            Assert.Equal(1, got.Navigation);
            Assert.Equal("", got.TargetId);
        }

        [Fact]
        public void Target_order_round_trips_without_a_point()
        {
            var sent = new MoveParty { Kind = MoveKind.GoToSettlement, TargetId = "town_V1", TargetPort = true, Navigation = 3 };
            NetDataWriter encoded = MessageCodec.Encode(sent);
            MoveParty got = RoundTrip(sent);
            Assert.Equal(MoveKind.GoToSettlement, got.Kind);
            Assert.Equal("town_V1", got.TargetId);
            Assert.True(got.TargetPort);
            Assert.Equal(3, got.Navigation);

            var hold = MessageCodec.Encode(new MoveParty { Kind = MoveKind.Hold });
            Assert.Equal(2 + 3, hold.Length); // type + kind + flags + navigation
            Assert.True(encoded.Length > hold.Length);
        }

        [Fact]
        public void Unknown_kind_is_a_protocol_error()
        {
            NetDataWriter w = MessageCodec.Encode(new MoveParty { Kind = MoveKind.Hold });
            w.Data[2] = 99;
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }

        [Fact]
        public void Settlement_command_round_trips_and_rejects_unknown_kinds()
        {
            var sent = new SettlementCommand { Kind = SettlementCommandKind.Leave, SettlementId = "town_V3" };
            var got = (SettlementCommand)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(sent)));
            Assert.Equal(SettlementCommandKind.Leave, got.Kind);
            Assert.Equal("town_V3", got.SettlementId);

            NetDataWriter w = MessageCodec.Encode(sent);
            w.Data[2] = 0;
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }

        [Fact]
        public void Inventory_command_round_trips_with_its_transfers()
        {
            var sent = new InventoryCommand
            {
                Sequence = 300,
                Kind = InventoryKind.SettlementTrade,
                TargetId = "town_V1",
                AcceptTraderOffer = true,
                ClientTotal = -1250,
            };
            sent.Transfers.Add(new ItemTransfer { Amount = 12, FromSide = 0, ToSide = 1, ItemId = "grain", ElementAmount = 40 });
            sent.Transfers.Add(new ItemTransfer
            {
                Amount = 1, FromSide = 1, ToSide = 3, ItemId = "sword_1", ModifierId = "rusty", ElementAmount = 1,
                ToEquipmentIndex = 0, CharacterId = "lord_mbmp_1",
            });

            var got = (InventoryCommand)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(sent)));
            Assert.Equal(300u, got.Sequence);
            Assert.Equal(InventoryKind.SettlementTrade, got.Kind);
            Assert.Equal("town_V1", got.TargetId);
            Assert.True(got.AcceptTraderOffer);
            Assert.Equal(-1250, got.ClientTotal);
            Assert.Equal(2, got.Transfers.Count);
            Assert.Equal("grain", got.Transfers[0].ItemId);
            Assert.Equal(12, got.Transfers[0].Amount);
            Assert.Equal(-1, got.Transfers[0].FromEquipmentIndex);
            Assert.Equal("rusty", got.Transfers[1].ModifierId);
            Assert.Equal(3, got.Transfers[1].ToSide);
            Assert.Equal(0, got.Transfers[1].ToEquipmentIndex);
            Assert.Equal("lord_mbmp_1", got.Transfers[1].CharacterId);

            var result = new CommandResult { For = MessageType.InventoryCommand, Sequence = 300, Applied = false, Total = 17, Count = 3, Error = "not enough gold" };
            var back = (CommandResult)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(result)));
            Assert.Equal(MessageType.InventoryCommand, back.For);
            Assert.Equal(300u, back.Sequence);
            Assert.Equal(3, back.Count);
            Assert.False(back.Applied);
            Assert.Equal(17, back.Total);
            Assert.Equal("not enough gold", back.Error);
        }

        [Fact]
        public void Recruit_command_round_trips()
        {
            var sent = new RecruitCommand { Sequence = 7, SettlementId = "town_V2" };
            sent.Volunteers.Add(new Volunteer { NotableId = "notable_1", Index = 0, TroopId = "vlandian_recruit" });
            sent.Volunteers.Add(new Volunteer { NotableId = "notable_2", Index = 5, TroopId = "vlandian_footman" });
            var got = (RecruitCommand)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(sent)));
            Assert.Equal(7u, got.Sequence);
            Assert.Equal("town_V2", got.SettlementId);
            Assert.Equal(2, got.Volunteers.Count);
            Assert.Equal("notable_2", got.Volunteers[1].NotableId);
            Assert.Equal(5, got.Volunteers[1].Index);
            Assert.Equal("vlandian_footman", got.Volunteers[1].TroopId);
        }

        [Fact]
        public void Army_command_round_trips()
        {
            var sent = new ArmyCommand { Sequence = 9, Disband = true, CohesionBoosts = 2, ShownCost = 143 };
            sent.CallPartyIds.Add("lord_4_1_party_1");
            sent.CallPartyIds.Add("lord_4_5_party_1");
            sent.ReleasePartyIds.Add("lord_4_7_party_1");
            var got = (ArmyCommand)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(sent)));
            Assert.Equal(9u, got.Sequence);
            Assert.Equal(new[] { "lord_4_1_party_1", "lord_4_5_party_1" }, got.CallPartyIds);
            Assert.Equal(new[] { "lord_4_7_party_1" }, got.ReleasePartyIds);
            Assert.True(got.Disband);
            Assert.Equal(2, got.CohesionBoosts);
            Assert.Equal(143, got.ShownCost);
        }

        [Fact]
        public void Army_command_rejects_too_many_parties()
        {
            NetDataWriter w = MessageCodec.Encode(new ArmyCommand { Sequence = 1 });
            w.Data[3] = 0xFF; // type (2 bytes), sequence (1 byte), call count varint: 0xFF 0xFF... is > MaxParties
            w.Data[4] = 0x7F;
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }

        [Fact]
        public void Party_meeting_round_trips_and_rejects_unknown_kinds()
        {
            var sent = new PartyMeeting { Kind = MeetingKind.Begin, TargetId = "caravan_template_vlandia_1" };
            var got = (PartyMeeting)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(sent)));
            Assert.Equal(MeetingKind.Begin, got.Kind);
            Assert.Equal("caravan_template_vlandia_1", got.TargetId);

            NetDataWriter w = MessageCodec.Encode(sent);
            w.Data[2] = 7;
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }

        [Fact]
        public void Captivity_message_round_trips_and_rejects_unknown_kinds()
        {
            var sent = new CaptivityMessage { Kind = CaptivityKind.Offer, Gold = 1234 };
            var got = (CaptivityMessage)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(sent)));
            Assert.Equal(CaptivityKind.Offer, got.Kind);
            Assert.Equal(1234, got.Gold);

            NetDataWriter w = MessageCodec.Encode(sent);
            w.Data[2] = 9;
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }

        [Fact]
        public void Encounter_messages_round_trip()
        {
            T Copy<T>(T m) where T : IMessage => (T)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(m)));

            var offer = Copy(new EncounterOffer { EnemyId = "looters_1", PlayerAttacks = true, CanFight = true, RetreatCost = -1, Seconds = 90 });
            Assert.Equal("caught looters_1, retreat costs -1", offer.ToString());
            Assert.Equal(90, offer.Seconds);
            Assert.Equal("Surrender looters_1", Copy(new EncounterChoice { Action = EncounterAction.Surrender, EnemyId = "looters_1" }).ToString());
            var result = new EncounterResult { Outcome = EncounterOutcome.Won, EnemyName = "Looters", Died = 1, Wounded = 2, Prisoners = 3, Items = 4, Gold = -5, Renown = 1.5f };
            Assert.Equal(result.ToString(), Copy(result).ToString());
            Assert.True(Copy(new PlayerBusy { Busy = true }).Busy);
        }

        [Fact]
        public void Inventory_command_rejects_unknown_kinds()
        {
            NetDataWriter w = MessageCodec.Encode(new InventoryCommand { Sequence = 1, Kind = InventoryKind.Party });
            w.Data[3] = 9; // type (2 bytes), sequence (1 byte), kind
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));
        }

        [Fact]
        public void Throttle_limits_points_and_always_delivers_the_latest()
        {
            var throttle = new CommandThrottle();
            MoveParty Point(float x) => new MoveParty { Kind = MoveKind.GoToPoint, X = x };

            Assert.NotNull(throttle.Offer(Point(1), 0.00));
            Assert.Null(throttle.Offer(Point(2), 0.02));
            Assert.Null(throttle.Offer(Point(3), 0.04));
            Assert.Null(throttle.Poll(0.05));
            Assert.Equal(3, throttle.Poll(0.11).X);
            Assert.Null(throttle.Poll(0.30)); // nothing pending
        }

        [Fact]
        public void Non_point_orders_are_immediate_and_supersede_a_pending_point()
        {
            var throttle = new CommandThrottle();
            Assert.NotNull(throttle.Offer(new MoveParty { Kind = MoveKind.GoToPoint }, 0.0));
            Assert.Null(throttle.Offer(new MoveParty { Kind = MoveKind.GoToPoint, X = 5 }, 0.01));
            Assert.Equal(MoveKind.Hold, throttle.Offer(new MoveParty { Kind = MoveKind.Hold }, 0.02).Kind);
            Assert.Null(throttle.Poll(1.0));
        }
    }
}

using LiteNetLib.Utils;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using Xunit;

namespace MbMultiplayer.Core.Tests
{
    public sealed class PlayerScreenCommandTests
    {
        private readonly struct PartyMoveSize
        {
            public readonly int Bytes;

            public PartyMoveSize(PartyMove move)
            {
                var w = new NetDataWriter();
                move.Write(w);
                Bytes = w.Length;
            }
        }

        private static T Copy<T>(T message) where T : IMessage =>
            (T)MessageCodec.Decode(new NetDataReader(MessageCodec.Encode(message)));

        [Fact]
        public void Party_screen_command_round_trips_with_its_moves()
        {
            var sent = new PartyScreenCommand { Sequence = 7, Kind = PartyScreenKind.ManageGarrison, TargetId = "town_EN1" };
            sent.Moves.Add(new PartyMove { Kind = PartyMoveKind.Upgrade, TroopId = "imperial_recruit", Count = 3, Index = 2, UpgradeTarget = 1 });
            sent.Moves.Add(new PartyMove { Kind = PartyMoveKind.Sort, SortType = 4, Ascending = true });
            sent.Moves.Add(new PartyMove { Kind = PartyMoveKind.Transfer, FromParty = false, Prisoners = true, TroopId = "looter", Count = 200, Wounded = 130 });
            PartyScreenCommand got = Copy(sent);

            Assert.Equal(7u, got.Sequence);
            Assert.Equal(PartyScreenKind.ManageGarrison, got.Kind);
            Assert.Equal("town_EN1", got.TargetId);
            Assert.Equal(3, got.Moves.Count);
            PartyMove upgrade = got.Moves[0], sort = got.Moves[1], transfer = got.Moves[2];
            Assert.Equal(PartyMoveKind.Upgrade, upgrade.Kind);
            Assert.True(upgrade.FromParty);
            Assert.False(upgrade.Prisoners);
            Assert.Equal("imperial_recruit", upgrade.TroopId);
            Assert.Equal(3, upgrade.Count);
            Assert.Equal(2, upgrade.Index);
            Assert.Equal(1, upgrade.UpgradeTarget);
            Assert.Equal(4, sort.SortType);
            Assert.True(sort.Ascending);
            Assert.True(sort.OnlyOrder);
            Assert.False(transfer.FromParty);
            Assert.True(transfer.Prisoners);
            Assert.False(transfer.OnlyOrder);
            Assert.Equal(200, transfer.Count);
            Assert.Equal(130, transfer.Wounded);
            Assert.Equal(-1, transfer.Index);
        }

        [Fact]
        public void Party_screen_command_rejects_unknown_moves_and_absurd_numbers()
        {
            NetDataWriter w = MessageCodec.Encode(new PartyScreenCommand { Sequence = 1, Moves = { new PartyMove { Kind = PartyMoveKind.Shift } } });
            int move = w.Length - new PartyMoveSize(new PartyMove { Kind = PartyMoveKind.Shift }).Bytes;
            w.Data[move] = 77;
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));

            w = MessageCodec.Encode(new PartyScreenCommand { Sequence = 1 });
            w.Data[3] = 99; // type (2 bytes), sequence, screen
            Assert.Throws<ProtocolException>(() => MessageCodec.Decode(new NetDataReader(w)));

            var absurd = new PartyMove { Kind = PartyMoveKind.Transfer, TroopId = "x", Count = PartyScreenCommand.MaxTroops + 1 };
            Assert.Throws<ProtocolException>(() => Copy(new PartyScreenCommand { Moves = { absurd } }));
        }

        [Fact]
        public void Clan_command_round_trips_and_rejects_unknown_orders_and_long_names()
        {
            ClanCommand got = Copy(new ClanCommand { Sequence = 9, Order = ClanOrder.AssignRole, HeroId = "wanderer_1", TargetId = "player_party", Value = -3, Text = "Имя" });
            Assert.Equal(9u, got.Sequence);
            Assert.Equal(ClanOrder.AssignRole, got.Order);
            Assert.Equal("wanderer_1", got.HeroId);
            Assert.Equal("player_party", got.TargetId);
            Assert.Equal(-3, got.Value);
            Assert.Equal("Имя", got.Text);
            Assert.Throws<ProtocolException>(() => Copy(new ClanCommand { Order = (ClanOrder)77 }));
            Assert.Throws<ProtocolException>(() => Copy(new ClanCommand { Order = ClanOrder.RenameClan, Text = new string('x', ClanCommand.MaxText + 1) }));
        }

        [Fact]
        public void Conversation_command_round_trips()
        {
            var got = Copy(new ConversationCommand { Sequence = 4, PartyId = "lord_4_23_party_1", HeroId = "lord_4_23", LineId = "lord_ask_exit_service_confirm" });
            Assert.Equal(4u, got.Sequence);
            Assert.Equal("lord_4_23_party_1", got.PartyId);
            Assert.Equal("lord_4_23", got.HeroId);
            Assert.Equal("lord_ask_exit_service_confirm", got.LineId);
        }

        [Fact]
        public void Player_notice_round_trips_and_is_cut_when_too_long()
        {
            var got = Copy(new PlayerNotice { Quick = true, Color = 0xFF10A0F0, Text = "Вы заплатили 565." });
            Assert.True(got.Quick);
            Assert.Equal(0xFF10A0F0u, got.Color);
            Assert.Equal("Вы заплатили 565.", got.Text);
            Assert.Equal(PlayerNotice.MaxText, Copy(new PlayerNotice { Text = new string('x', PlayerNotice.MaxText + 1) }).Text.Length);
        }

        [Fact]
        public void Development_command_round_trips()
        {
            var hero = new HeroDevelopment { HeroId = "lord_mbmp_1" };
            hero.Perks.Add("first");
            hero.Perks.Add("second");
            hero.Attributes["vigor"] = 2;
            hero.Focus["OneHanded"] = 3;
            hero.Focus["Bow"] = 1;
            DevelopmentCommand got = Copy(new DevelopmentCommand { Sequence = 9, Heroes = { hero, new HeroDevelopment { HeroId = "companion_1" } } });

            Assert.Equal(9u, got.Sequence);
            Assert.Equal(2, got.Heroes.Count);
            Assert.Equal(hero.Perks, got.Heroes[0].Perks);
            Assert.Equal(2, got.Heroes[0].Attributes["vigor"]);
            Assert.Equal(4, got.Heroes[0].FocusPoints);
            Assert.True(got.Heroes[1].IsEmpty);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(DevelopmentCommand.MaxPoints + 1)]
        [InlineData(-1)]
        public void Development_command_rejects_points_no_screen_can_give(int points)
        {
            var hero = new HeroDevelopment { HeroId = "h" };
            hero.Focus["Bow"] = points;
            Assert.Throws<ProtocolException>(() => Copy(new DevelopmentCommand { Heroes = { hero } }));
        }
    }
}

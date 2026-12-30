using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Library;

namespace MbMultiplayer.Commands
{
    /// <summary>
    /// Host side of player commands (M2.3): checks an order from a remote player and applies it to
    /// that player's own party with the same calls the map UI makes for the main party.
    /// </summary>
    internal static class HostCommands
    {
        private static int _logged;

        public static void OnMove(RemotePlayer player, MoveParty command)
        {
            string error = Apply(player, command);
            if (error == null)
            {
                LastOrder[player.HeroId] = command;
                Interrupted.Remove(player.HeroId);
            }
            // Keyboard movement sends up to 10 orders a second: log the first ones and every refusal.
            if (error != null) ModLog.Info($"[Commands] {player.Name}: {command} refused: {error}");
            else if (_logged++ < 50) ModLog.Info($"[Commands] {player.Name}: {command}");
        }

        private static readonly Dictionary<string, MoveParty> LastOrder = new Dictionary<string, MoveParty>();
        private static readonly HashSet<string> Interrupted = new HashSet<string>();

        /// <summary>
        /// R9: while the player is in a menu, a conversation or a full screen, their party waits where it
        /// is and nobody attacks it (RemoteBattles); then it goes on with the order it had.
        /// </summary>
        public static void OnBusy(RemotePlayer player, PlayerBusy message)
        {
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            RemoteBattles.OnBusy(hero, message.Busy);
            MobileParty party = hero?.PartyBelongedTo;
            bool free = party != null && party.LeaderHero == hero && party.IsActive && party.CurrentSettlement == null && party.MapEvent == null
                        && (party.Army == null || party.Army.LeaderParty == party)
                        && !RemoteBattles.IsChoosing(party) && RemoteMeetings.TargetOf(party) == null;
            if (message.Busy)
            {
                if (!free || party.DefaultBehavior == AiBehavior.Hold || !LastOrder.ContainsKey(player.HeroId)) return;
                Interrupted.Add(player.HeroId);
                party.SetMoveModeHold();
                ModLog.Info($"[Commands] {player.Name} is busy: {party.StringId} waits");
            }
            else if (Interrupted.Remove(player.HeroId) && free)
            {
                string error = Apply(player, LastOrder[player.HeroId]);
                ModLog.Info($"[Commands] {player.Name} is back: {party.StringId} goes on ({error ?? LastOrder[player.HeroId].ToString()})");
            }
        }

        public static void Clear()
        {
            LastOrder.Clear();
            Interrupted.Clear();
        }

        public static void OnSettlement(RemotePlayer player, SettlementCommand command)
        {
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            string error = party == null || party.LeaderHero != hero ? "the player leads no party" : RemoteEncounters.Apply(party, command);
            ModLog.Info($"[Commands] {player.Name}: {command}{(error != null ? " refused: " + error : "")}");
        }

        public static void OnMeeting(RemotePlayer player, PartyMeeting command)
        {
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            ModLog.Info($"[Commands] {player.Name}: meeting {command}");
            if (party != null && party.LeaderHero == hero) RemoteMeetings.OnCommand(party, command);
        }

        public static void OnCaptivity(RemotePlayer player, CaptivityMessage command)
        {
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            string error = command.Kind == CaptivityKind.Accept ? RemoteCaptivity.Accept(hero, command.Gold) : "not a player's message";
            ModLog.Info($"[Commands] {player.Name}: captivity {command}{(error != null ? " refused: " + error : "")}");
        }

        public static void OnEncounter(RemotePlayer player, EncounterChoice command)
        {
            string error = RemoteBattles.Choose(CoopPlayersBehavior.FindHeroById(player.HeroId), command);
            ModLog.Info($"[Commands] {player.Name}: encounter {command}{(error != null ? " refused: " + error : "")}");
        }

        public static void OnRecruit(RemotePlayer player, RecruitCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Trade.HostRecruitment.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: recruit {command} -> {result}");
            if (result.Applied) CoopSession.Touch(touched);
            reply(result);
        }

        public static void OnArmy(RemotePlayer player, ArmyCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Armies.HostArmy.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: army {command} -> {result}");
            if (result.Applied) CoopSession.Touch(touched);
            reply(result);
        }

        public static void OnPartyScreen(RemotePlayer player, PartyScreenCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Screens.HostPartyScreen.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: party screen {command} -> {result}");
            CoopSession.Touch(touched);
            reply(result);
        }

        public static void OnClan(RemotePlayer player, ClanCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Screens.HostClan.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: clan {command} -> {result}");
            CoopSession.Touch(touched);
            reply(result);
        }

        public static void OnDevelopment(RemotePlayer player, DevelopmentCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Screens.HostDevelopment.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: development {command} -> {result}");
            CoopSession.Touch(touched);
            reply(result);
        }

        public static void OnConversation(RemotePlayer player, ConversationCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Conversations.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: says {command} -> {result}");
            if (result.Applied) CoopSession.Touch(touched);
            reply(result);
        }

        public static void OnInventory(RemotePlayer player, InventoryCommand command, Action<CommandResult> reply)
        {
            var touched = new List<object>();
            CommandResult result = Trade.HostInventory.Apply(player, command, touched);
            ModLog.Info($"[Commands] {player.Name}: inventory {command} -> {result}");
            if (result.Applied) CoopSession.Touch(touched);
            reply(result);
        }

        private static string Apply(RemotePlayer player, MoveParty command)
        {
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            if (party == null || party.LeaderHero != hero) return "the player leads no party";
            if (!party.IsActive) return "the party is not active";
            if (party.MapEvent != null) return "the party is in a battle";
            if (RemoteBattles.IsChoosing(party)) return "the party has met an enemy";
            if (party.Army != null && party.Army.LeaderParty != party) return "the party follows its army";

            var navigation = (MobileParty.NavigationType)command.Navigation;
            Settlement settlement = null;
            MobileParty target = null;
            switch (command.Kind)
            {
                case MoveKind.GoToPoint:
                    if (float.IsNaN(command.X) || float.IsNaN(command.Y) || !InsideMap(command.X, command.Y)) return "the point is outside the map";
                    break;
                case MoveKind.GoToSettlement:
                    settlement = Settlement.Find(command.TargetId);
                    if (settlement == null) return "unknown settlement";
                    break;
                case MoveKind.EngageParty:
                case MoveKind.EscortParty:
                case MoveKind.GoAroundParty:
                    target = Campaign.Current.CampaignObjectManager.Find<MobileParty>(command.TargetId);
                    if (target == null || !target.IsActive) return "unknown party";
                    if (target == party) return "the party cannot target itself";
                    break;
            }

            // Moving on ends a meeting (normally the client has ended it already).
            RemoteMeetings.End(party, "the player moved on", tellClient: true);
            // An order given in a settlement (normally the client leaves through its menu first)
            // walks the party out.
            if (party.CurrentSettlement != null && command.Kind != MoveKind.Hold) LeaveSettlementAction.ApplyForParty(party);

            switch (command.Kind)
            {
                case MoveKind.Hold:
                    party.SetMoveModeHold();
                    break;
                case MoveKind.GoToPoint:
                    party.SetMoveGoToPoint(new CampaignVec2(new Vec2(command.X, command.Y), command.OnLand), navigation);
                    break;
                case MoveKind.GoToSettlement:
                    party.SetMoveGoToSettlement(settlement, navigation, command.TargetPort);
                    break;
                case MoveKind.EngageParty:
                    party.SetMoveEngageParty(target, navigation);
                    break;
                case MoveKind.EscortParty:
                    party.SetMoveEscortParty(target, navigation, command.TargetPort);
                    break;
                case MoveKind.GoAroundParty:
                    party.SetMoveGoAroundParty(target, navigation);
                    break;
            }
            party.ForceAiNoPathMode = command.NoPath;
            // Turn the order into navigation now, as the game does for its main party (Campaign.RealTick),
            // instead of at the party's next AI check.
            party.Ai.CheckPartyNeedsUpdate();
            return null;
        }

        private static bool InsideMap(float x, float y)
        {
            Vec2 min = Campaign.MapMinimumPosition, max = Campaign.MapMaximumPosition;
            return x >= min.x && y >= min.y && x <= max.x && y <= max.y;
        }
    }
}

using HarmonyLib;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Core.Session;
using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Lines of a conversation that change the world (M2.6a). The client talks on its own, over its copy
    /// of the world; when such a line is reached, its consequence is not run there but sent to the host.
    /// The host never followed the conversation, so it checks the conditions of the lines that lead to
    /// this one, then runs the consequence as that player, with the same hero as the one talked to:
    /// the leader of the party met (RemoteMeetings) or somebody in the settlement the player is in.
    /// </summary>
    [UsesGameApi]
    internal static class Conversations
    {
        private sealed class Line
        {
            /// <summary>Player lines on the way here: each must be possible and clickable.</summary>
            public string[] Through = new string[0];

            /// <summary>Answers that would have turned the player down.</summary>
            public string[] Refusals = new string[0];
        }

        /// <summary>
        /// Only lines whose consequence needs nothing remembered from earlier lines: a behavior's fields
        /// set on the way (prices, chosen prisoners...) are the client's, not the host's.
        /// </summary>
        private static readonly Dictionary<string, Line> Lines = new Dictionary<string, Line>
        {
            // "Good, I'll have my men write up a simple contract": the player's clan becomes mercenary.
            ["mercenary_player_accepts_lord_answer"] = new Line
            {
                Through = new[] { "player_want_to_join_faction_as_mercenary_or_vassal", "player_is_offering_mercenary" },
                Refusals = new[]
                {
                    "player_want_to_join_faction_as_mercenary_king_answer", "player_want_to_join_faction_as_mercenary_king_answer_2",
                    "player_want_to_join_faction_as_mercenary_lord_answer", "player_want_to_join_faction_as_mercenary_lord_answer_2",
                },
            },
            // "Let my contract be ended."
            ["lord_ask_exit_service_confirm"] = new Line { Through = new[] { "player_want_to_end_mercenary_service" } },
            // "Right... here you are": a wanderer becomes a companion and joins the party (M2.6d).
            ["player_companion_hire_response_1"] = new Line { Through = new[] { "main_option_faction_hire" } },
            // A notable lends the clan their influence for money, or stops doing so.
            ["notable_support_player_decision_accept"] = new Line { Through = new[] { "notable_support_request" } },
            ["notable_support_end_agreement"] = new Line { Through = new[] { "notable_support_end" } },
        };

        private static readonly FieldInfo Sentences = GameApi.Field(typeof(ConversationManager), "_sentences");
        private static readonly FieldInfo Agents = GameApi.Field(typeof(ConversationManager), "_conversationAgents");
        private static readonly FieldInfo Party = GameApi.Field(typeof(ConversationManager), "_conversationParty");

        // ------------------------------------------------------------ client

        private static Action<IMessage> _send;
        private static uint _sequence;

        /// <summary>The host's answer to the last line (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            LastResult = null;
        }

        /// <summary>Whether the line's consequence belongs to the host; if so it has been sent.</summary>
        public static bool SendToHost(ConversationSentence line)
        {
            if (!Lines.ContainsKey(line.Id)) return false;
            Hero hero = Hero.OneToOneConversationHero;
            if (hero == null || ClientEncounters.Meeting == null && MobileParty.MainParty.CurrentSettlement == null)
            {
                ModLog.Info($"[Conversation] {line.Id} outside a meeting: nothing happens");
                return true;
            }
            var command = new ConversationCommand
            {
                Sequence = ++_sequence,
                PartyId = ClientEncounters.Meeting?.StringId ?? "",
                HeroId = hero.StringId,
                LineId = line.Id,
            };
            ModLog.Info($"[Conversation] -> host: {command}");
            _send?.Invoke(command);
            return true;
        }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            ModLog.Info($"[Conversation] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept this: " + result.Error));
        }

        // ------------------------------------------------------------ host

        public static CommandResult Apply(RemotePlayer player, ConversationCommand command, List<object> touched)
        {
            var result = new CommandResult { For = MessageType.ConversationCommand, Sequence = command.Sequence };
            Hero hero = CoopPlayersBehavior.FindHeroById(player.HeroId);
            MobileParty party = hero?.PartyBelongedTo;
            Hero other = null;
            string error = party == null || party.LeaderHero != hero ? "the player leads no party" : Find(party, command, out other);
            if (error == null) error = Say(hero, other, RemoteMeetings.TargetOf(party), command.LineId, dryRun: false);
            if (error == null)
            {
                foreach (object changed in new object[] { hero, hero.Clan, party, party.Party, party.MemberRoster, hero.Clan.Kingdom, other, other.Clan })
                {
                    if (changed != null) touched.Add(changed);
                }
            }
            result.Applied = error == null;
            result.Count = error == null ? 1 : 0;
            result.Error = error ?? "";
            return result;
        }

        /// <summary>Whom the player is talking to: null, or why they cannot be.</summary>
        private static string Find(MobileParty party, ConversationCommand command, out Hero other)
        {
            if (command.PartyId.Length > 0)
            {
                MobileParty met = RemoteMeetings.TargetOf(party);
                other = met?.LeaderHero;
                return met == null || met.StringId != command.PartyId ? "the conversation is over"
                    : other == null || other.StringId != command.HeroId ? "nobody to talk to"
                    : null;
            }
            Settlement settlement = party.CurrentSettlement;
            other = CoopPlayersBehavior.FindHeroById(command.HeroId);
            return settlement == null ? "the player is not in a settlement"
                : other == null || !other.IsAlive ? "nobody to talk to"
                : other.CurrentSettlement != settlement ? $"{other.Name} is no longer here"
                : other.IsPrisoner ? $"{other.Name} is a prisoner"
                : CoopPlayersBehavior.Current.IsPlayerHero(other) ? "another player"
                : null;
        }

        /// <summary>Whether the player could get to this line with this hero: null, or why not.</summary>
        public static string CannotSay(Hero player, Hero other, MobileParty otherParty, string lineId) => Say(player, other, otherParty, lineId, dryRun: true);

        private static string Say(Hero player, Hero other, MobileParty otherParty, string lineId, bool dryRun)
        {
            if (!Lines.TryGetValue(lineId, out Line line)) return $"{lineId} is not a line for the host";
            ConversationManager conversation = Campaign.Current.ConversationManager;
            var agents = (List<IAgent>)Agents.GetValue(conversation);
            // The host may be talking to someone themselves: put everything back afterwards.
            List<IAgent> ownAgents = agents.ToList();
            object ownParty = Party.GetValue(conversation);
            PlayerContext.Scope scope = PlayerContext.Enter(player);
            try
            {
                agents.Clear();
                agents.Add(new MapConversationAgent(other.CharacterObject));
                Party.SetValue(conversation, otherParty);

                foreach (string id in line.Through)
                {
                    ConversationSentence step = Find(conversation, id);
                    if (step == null) return $"no line {id} in this game";
                    string cannot = CannotChoose(step);
                    if (cannot != null) return cannot;
                }
                foreach (string id in line.Refusals)
                {
                    ConversationSentence refusal = Find(conversation, id);
                    if (refusal == null) return $"no line {id} in this game";
                    if (refusal.OnCondition == null || refusal.OnCondition()) return $"turned down ({id})";
                }
                ConversationSentence said = Find(conversation, lineId);
                if (said?.OnConsequence == null) return $"no line {lineId} in this game";
                string refused = CannotChoose(said);
                if (refused != null) return refused;
                if (!dryRun) said.OnConsequence();
                return null;
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Conversation] {lineId} of {player.StringId} to {other.StringId} failed", ex);
                return "error: " + ex.Message;
            }
            finally
            {
                PlayerContext.Exit(scope);
                agents.Clear();
                agents.AddRange(ownAgents);
                Party.SetValue(conversation, ownParty);
            }
        }

        private static string CannotChoose(ConversationSentence line)
        {
            if (line.OnCondition != null && !line.OnCondition()) return $"{line.Id} cannot be said now";
            if (line.OnClickableCondition != null && !line.OnClickableCondition(out TaleWorlds.Localization.TextObject hint)) return hint?.ToString() ?? $"{line.Id} is not available";
            return null;
        }

        private static ConversationSentence Find(ConversationManager conversation, string id) =>
            ((List<ConversationSentence>)Sentences.GetValue(conversation)).FirstOrDefault(s => s.Id == id);
    }
}

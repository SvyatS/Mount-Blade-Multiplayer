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
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Lines of a conversation that change the world (M2.6a). The client talks on its own, over its copy
    /// of the world; when such a line is reached, its consequence is not run there but sent to the host.
    /// The host never followed the conversation, so it checks the conditions of the lines that lead to
    /// this one, then runs the consequence as that player, with the party's leader as the one talked to.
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
            MobileParty party = ClientEncounters.Meeting;
            if (party == null)
            {
                ModLog.Info($"[Conversation] {line.Id} outside a meeting: nothing happens");
                return true;
            }
            var command = new ConversationCommand { Sequence = ++_sequence, PartyId = party.StringId, LineId = line.Id };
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
            MobileParty party = hero?.PartyBelongedTo, other = RemoteMeetings.TargetOf(party);
            string error = party == null || party.LeaderHero != hero ? "the player leads no party"
                : other == null || other.StringId != command.PartyId ? "the conversation is over"
                : other.LeaderHero == null ? "nobody to talk to"
                : Say(hero, other, command.LineId, dryRun: false);
            if (error == null)
            {
                foreach (object changed in new object[] { hero, hero.Clan, party, hero.Clan.Kingdom, other.LeaderHero, other.LeaderHero.Clan })
                {
                    if (changed != null) touched.Add(changed);
                }
            }
            result.Applied = error == null;
            result.Count = error == null ? 1 : 0;
            result.Error = error ?? "";
            return result;
        }

        /// <summary>Whether the player could get to this line with the party's leader: null, or why not.</summary>
        public static string CannotSay(Hero player, MobileParty other, string lineId) => Say(player, other, lineId, dryRun: true);

        private static string Say(Hero player, MobileParty other, string lineId, bool dryRun)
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
                agents.Add(new MapConversationAgent(other.LeaderHero.CharacterObject));
                Party.SetValue(conversation, other);

                foreach (string id in line.Through)
                {
                    ConversationSentence step = Find(conversation, id);
                    if (step == null) return $"no line {id} in this game";
                    if (step.OnCondition != null && !step.OnCondition()) return $"{id} cannot be said now";
                    if (step.OnClickableCondition != null && !step.OnClickableCondition(out TaleWorlds.Localization.TextObject hint)) return hint?.ToString() ?? $"{id} is not available";
                }
                foreach (string id in line.Refusals)
                {
                    ConversationSentence refusal = Find(conversation, id);
                    if (refusal == null) return $"no line {id} in this game";
                    if (refusal.OnCondition == null || refusal.OnCondition()) return $"turned down ({id})";
                }
                ConversationSentence said = Find(conversation, lineId);
                if (said?.OnConsequence == null) return $"no line {lineId} in this game";
                if (said.OnCondition != null && !said.OnCondition()) return $"{lineId} cannot be said now";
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

        private static ConversationSentence Find(ConversationManager conversation, string id) =>
            ((List<ConversationSentence>)Sentences.GetValue(conversation)).FirstOrDefault(s => s.Id == id);
    }
}

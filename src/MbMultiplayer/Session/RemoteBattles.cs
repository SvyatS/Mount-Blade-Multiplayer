using Helpers;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.MapEvents;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: a remote player's party and a hostile party meet (M2, D30). The host holds both and
    /// asks the player: send troops, get away, surrender. A battle is the game's ordinary battle
    /// between AI parties: the remote party is no "main party" to it, so the host's campaign simulates
    /// it, shares out loot and prisoners and takes the beaten hero captive (RemoteCaptivity) by itself.
    ///
    /// Only one player is ever in such a battle, so the autobattle is allowed (R11); the host cannot
    /// join it. Armies of players do not fight yet (M4).
    /// </summary>
    [UsesGameApi]
    internal static class RemoteBattles
    {
        /// <summary>Then the host decides: the caught party fights, the one that attacked leaves.</summary>
        private const int SecondsToChoose = 90;

        /// <summary>Peace after an encounter, as PlayerEncounter.ProtectPlayerSide gives the main party.</summary>
        private const float ProtectionHours = 4f;

        private static readonly Action<MapEvent, BattleSideEnum> DoSurrender =
            GameApi.Delegate<Action<MapEvent, BattleSideEnum>>(GameApi.Method(typeof(MapEvent), "DoSurrender"));

        private sealed class Encounter
        {
            public MobileParty Enemy;
            public bool PlayerAttacks, CanFight, EnemyHadNoDecisions;
            public int RetreatCost;
            public double Started;
        }

        private sealed class Battle
        {
            public MapEvent Event;
            public MapEventParty Own;
            public BattleSideEnum Side;
            public string EnemyName;
            public int Gold, Items, Prisoners;
        }

        private static readonly Dictionary<MobileParty, Encounter> Encounters = new Dictionary<MobileParty, Encounter>();
        private static readonly Dictionary<MobileParty, Battle> Battles = new Dictionary<MobileParty, Battle>();
        private static readonly HashSet<string> Busy = new HashSet<string>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static int _refusals;

        public static bool IsChoosing(MobileParty party) => party != null && Encounters.ContainsKey(party);

        public static bool IsHeld(MobileParty party) => Encounters.Values.Any(e => e.Enemy == party);

        /// <summary>A battle a remote player's party is in: the host's own party stays out (two players, no autobattle).</summary>
        public static bool InRemoteBattle(MobileParty party) => party?.MapEvent != null && Battles.Values.Any(b => b.Event == party.MapEvent);

        public static void OnBusy(Hero hero, bool busy)
        {
            if (hero == null) return;
            if (busy) Busy.Add(hero.StringId);
            else Busy.Remove(hero.StringId);
        }

        /// <summary>Whether anyone may go after this remote party: its player is here, on the map and not under protection.</summary>
        public static bool CanBeAttacked(MobileParty party) =>
            party.IsActive && party.MapEvent == null && party.CurrentSettlement == null && party.Army == null && !party.ShouldBeIgnored
            && !Encounters.ContainsKey(party) && RemoteMeetings.TargetOf(party) == null
            && party.LeaderHero != null && !Busy.Contains(party.LeaderHero.StringId) && CoopSession.IsInGame(party.LeaderHero);

        /// <summary>Why these two cannot fight, or null.</summary>
        private static string CannotMeet(MobileParty party, MobileParty enemy)
        {
            if (enemy == null || !enemy.IsActive) return "no party";
            if (enemy.IsMainParty || RemotePlayers.IsRemoteParty(enemy)) return "another player";
            if (!FactionManager.IsAtWarAgainstFaction(party.MapFaction, enemy.MapFaction)) return "not hostile";
            if (enemy.MapEvent != null || enemy.SiegeEvent != null) return "in a battle";
            if (enemy.CurrentSettlement != null) return "in a settlement";
            if (enemy.IsCurrentlyAtSea || party.IsCurrentlyAtSea) return "at sea";
            if (IsHeld(enemy) || RemoteMeetings.IsHeld(enemy)) return "already meeting someone";
            if (!CanBeAttacked(party)) return "the player is busy";
            return null;
        }

        /// <summary>Starts the encounter; returns why not, or null.</summary>
        public static string Start(MobileParty party, MobileParty enemy, bool playerAttacks)
        {
            enemy = enemy?.AttachedTo ?? enemy;
            string refusal = CannotMeet(party, enemy);
            if (refusal != null) return refusal;
            var encounter = new Encounter
            {
                Enemy = enemy,
                PlayerAttacks = playerAttacks,
                CanFight = party.Party.NumberOfHealthyMembers > 0,
                RetreatCost = playerAttacks ? 0 : RetreatCost(party, enemy),
                EnemyHadNoDecisions = enemy.Ai.DoNotMakeNewDecisions,
                Started = Clock.Elapsed.TotalSeconds,
            };
            Encounters[party] = encounter;
            party.SetMoveModeHold();
            if (!encounter.EnemyHadNoDecisions) enemy.Ai.SetDoNotMakeNewDecisions(true);
            enemy.SetMoveModeHold();
            var offer = new EncounterOffer
            {
                EnemyId = enemy.StringId, PlayerAttacks = playerAttacks, CanFight = encounter.CanFight,
                RetreatCost = encounter.RetreatCost, Seconds = SecondsToChoose,
            };
            ModLog.Info($"[Battles] {party.StringId} ({party.MemberRoster.TotalManCount}) {offer} ({enemy.MemberRoster.TotalManCount})");
            CoopSession.SendToHero(party.LeaderHero, offer);
            return null;
        }

        /// <summary>An AI party reached a remote player's party.</summary>
        public static void OnEngaged(MobileParty party, MobileParty enemy)
        {
            if (IsChoosing(party)) return;
            string refusal = Start(party, enemy, playerAttacks: false);
            if (refusal != null && _refusals++ < 20) ModLog.Info($"[Battles] {enemy?.StringId} reached {party.StringId}, no encounter: {refusal}");
        }

        // ------------------------------------------------------------ the choice

        /// <summary>The player's answer. Returns an error, or null.</summary>
        public static string Choose(Hero hero, EncounterChoice choice)
        {
            MobileParty party = hero?.PartyBelongedTo;
            if (party == null || !Encounters.TryGetValue(party, out Encounter encounter)) return "no encounter";
            if (encounter.Enemy.StringId != choice.EnemyId) return $"the encounter is with {encounter.Enemy.StringId}";
            if (choice.Action == EncounterAction.SendTroops && !encounter.CanFight) return "nobody is able to fight";
            if (choice.Action == EncounterAction.Retreat && encounter.RetreatCost < 0) return "not enough soldiers to get away";
            Apply(party, encounter, choice.Action);
            return null;
        }

        private static void Apply(MobileParty party, Encounter encounter, EncounterAction action)
        {
            Release(party);
            MobileParty enemy = encounter.Enemy;
            if (action == EncounterAction.Retreat)
            {
                if (encounter.RetreatCost > 0) PayForRetreat(party, encounter.RetreatCost);
                party.IgnoreForHours(ProtectionHours);
                ModLog.Info($"[Battles] {party.StringId} leaves {enemy.StringId}, {encounter.RetreatCost} soldiers lost");
                CoopSession.SendToHero(party.LeaderHero, new EncounterResult { Outcome = EncounterOutcome.NoBattle, EnemyName = enemy.Name.ToString(), Died = encounter.RetreatCost });
                return;
            }

            MobileParty attacker = encounter.PlayerAttacks ? party : enemy, defender = encounter.PlayerAttacks ? enemy : party;
            StartBattleAction.Apply(attacker.Party, defender.Party);
            MapEvent battle = party.MapEvent;
            if (battle == null)
            {
                ModLog.Error($"[Battles] No battle started between {attacker.StringId} and {defender.StringId}");
                CoopSession.SendToHero(party.LeaderHero, new EncounterResult { Outcome = EncounterOutcome.NoBattle, EnemyName = enemy.Name.ToString() });
                return;
            }
            Battles[party] = new Battle
            {
                Event = battle,
                Own = party.MapEventSide.Parties.First(p => p.Party == party.Party),
                Side = party.Party.Side,
                EnemyName = enemy.Name.ToString(),
                Gold = party.LeaderHero.Gold,
                Items = CountItems(party),
                Prisoners = party.PrisonRoster.TotalManCount,
            };
            ModLog.Info($"[Battles] {attacker.StringId} attacks {defender.StringId}{(action == EncounterAction.Surrender ? "; the player surrenders" : "")}");
            if (action == EncounterAction.Surrender)
            {
                DoSurrender(battle, party.Party.Side);
                if (!battle.IsFinalized) battle.FinalizeEvent();
            }
            CoopSession.Touch(new object[] { party, party.Party, enemy, enemy.Party });
        }

        private static void Release(MobileParty party)
        {
            if (!Encounters.TryGetValue(party, out Encounter encounter)) return;
            Encounters.Remove(party);
            MobileParty enemy = encounter.Enemy;
            if (!enemy.IsActive) return;
            if (!encounter.EnemyHadNoDecisions) enemy.Ai.SetDoNotMakeNewDecisions(false);
            enemy.Ai.RethinkAtNextHourlyTick = true;
            enemy.Ai.CheckPartyNeedsUpdate();
        }

        // ------------------------------------------------------------ getting away

        /// <summary>As DefaultTroopSacrificeModel, which needs a battle of the main party; -1: not enough soldiers.</summary>
        private static int RetreatCost(MobileParty party, MobileParty enemy)
        {
            int healthy = party.MemberRoster.TotalHealthyCount - party.MemberRoster.TotalHeroes;
            if (healthy <= 8) return -1;
            float odds = Math.Min(3f, enemy.Party.EstimatedStrength / (party.Party.EstimatedStrength + 1f));
            var cost = new ExplainedNumber(party.Party.NumberOfRegularMembers * MathF.Pow(odds, 1.3f) * 0.1f + 5f);
            SkillHelper.AddSkillBonusForCharacter(DefaultSkillEffects.TacticsTroopSacrificeReduction, party.LeaderHero.CharacterObject, ref cost);
            int lost = Math.Max(1, MathF.Round(cost.ResultNumber));
            return lost <= healthy ? lost : -1;
        }

        /// <summary>As the encounter menu's "try to get away": the weakest soldiers and a part of the baggage.</summary>
        private static void PayForRetreat(MobileParty party, int soldiers)
        {
            for (int i = 0; i < soldiers; i++)
            {
                List<TroopRosterElement> regulars = party.MemberRoster.GetTroopRoster().Where(e => !e.Character.IsHero && e.Number > 0).ToList();
                if (regulars.Count == 0) break;
                TroopRosterElement weakest = regulars.OrderBy(e => e.Character.Level - (e.WoundedNumber > 0 ? 0.5f : 0f)).First();
                party.MemberRoster.AddToCounts(weakest.Character, -1, insertAtFront: false, weakest.WoundedNumber > 0 ? -1 : 0);
            }
            foreach (ItemRosterElement item in party.ItemRoster.ToList())
            {
                if (item.EquipmentElement.Item.NotMerchandise || item.EquipmentElement.Item.IsBannerItem) continue;
                int lost = MathF.Floor(item.Amount * 0.15f);
                if (lost > 0) party.ItemRoster.AddToCounts(item.EquipmentElement, -lost);
            }
            CoopSession.Touch(new object[] { party, party.Party });
        }

        // ------------------------------------------------------------ every frame

        public static void Tick()
        {
            double now = Clock.Elapsed.TotalSeconds;
            foreach (KeyValuePair<MobileParty, Encounter> pair in Encounters.ToList())
            {
                MobileParty party = pair.Key;
                Encounter encounter = pair.Value;
                string over = !RemotePlayers.IsRemoteParty(party) || !party.IsActive ? "the player's party is gone"
                    : !encounter.Enemy.IsActive ? "the enemy is gone"
                    : party.MapEvent != null || encounter.Enemy.MapEvent != null ? "another battle"
                    : !FactionManager.IsAtWarAgainstFaction(party.MapFaction, encounter.Enemy.MapFaction) ? "peace"
                    : !CoopSession.IsInGame(party.LeaderHero) ? "the player left"
                    : null;
                if (over != null)
                {
                    Release(party);
                    party.IgnoreForHours(ProtectionHours);
                    ModLog.Info($"[Battles] {party.StringId} and {encounter.Enemy.StringId}: no battle ({over})");
                    CoopSession.SendToHero(party.LeaderHero, new EncounterResult { Outcome = EncounterOutcome.NoBattle, EnemyName = encounter.Enemy.Name?.ToString() ?? "" });
                }
                else if (now - encounter.Started > SecondsToChoose)
                {
                    ModLog.Info($"[Battles] {party.StringId}: no answer in {SecondsToChoose} s");
                    Apply(party, encounter, encounter.PlayerAttacks ? EncounterAction.Retreat
                        : encounter.CanFight ? EncounterAction.SendTroops : EncounterAction.Surrender);
                }
            }
            foreach (KeyValuePair<MobileParty, Battle> pair in Battles.ToList())
            {
                if (pair.Key.MapEvent == pair.Value.Event && !pair.Value.Event.IsFinalized) continue;
                Battles.Remove(pair.Key);
                Report(pair.Key, pair.Value);
            }
        }

        private static void Report(MobileParty party, Battle battle)
        {
            Hero hero = ((TaleWorlds.CampaignSystem.Party.PartyComponents.LordPartyComponent)party.PartyComponent).Owner;
            BattleSideEnum winner = battle.Event.WinningSide;
            bool won = winner == battle.Side;
            var result = new EncounterResult
            {
                Outcome = won ? EncounterOutcome.Won : winner == BattleSideEnum.None ? EncounterOutcome.Undecided : EncounterOutcome.Lost,
                EnemyName = battle.EnemyName,
                Died = battle.Own.DiedInBattle.TotalManCount,
                Wounded = battle.Own.WoundedInBattle.TotalManCount,
                Gold = hero.Gold - battle.Gold,
                Renown = won ? battle.Own.GainedRenown : 0f,
            };
            if (won)
            {
                result.Prisoners = Math.Max(0, party.PrisonRoster.TotalManCount - battle.Prisoners);
                result.Items = Math.Max(0, CountItems(party) - battle.Items);
            }
            ModLog.Info($"[Battles] {party.StringId}: {result}");
            CoopSession.SendToHero(hero, result);
            if (hero.IsPrisoner || !party.IsActive) return;
            party.SetMoveModeHold();
            party.IgnoreForHours(ProtectionHours);
            CoopSession.Touch(new object[] { party, party.Party });
        }

        private static int CountItems(MobileParty party) => party.ItemRoster.Sum(e => e.Amount);

        public static void Clear()
        {
            if (Campaign.Current != null)
            {
                foreach (MobileParty party in Encounters.Keys.ToList()) Release(party);
            }
            Encounters.Clear();
            Battles.Clear();
            Busy.Clear();
        }
    }
}

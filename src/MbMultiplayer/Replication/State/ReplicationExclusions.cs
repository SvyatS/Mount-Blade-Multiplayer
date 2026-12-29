using HarmonyLib;
using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Per-member replication policy of the general state channel. Names are "DeclaringType.Member"
    /// as declared in the game.
    /// </summary>
    internal static class ReplicationExclusions
    {
        /// <summary>
        /// Local to each player: never replicated (who "the player" is, fog of war, the host's own
        /// open menu and encounter).
        /// </summary>
        private static readonly HashSet<string> LocalOnly = new HashSet<string>
        {
            "MobileParty._isVisible",
            "MobileParty._isInspected",
            "Settlement._isVisible",
            "MapEvent._isVisible",

            // What "the player" knows of a hero: met, heard of, last seen near, and which events the
            // hero has already talked about with them. Each player their own (M2.6a).
            "Hero._hasMet",
            "Hero._isKnownToPlayer",
            "Hero.LastMeetingTimeWithPlayer",
            "Hero.LastKnownClosestSettlement",
            "Hero.LastExaminedLogEntryID",

            "Game.PlayerTroop",
            "Campaign.PlayerDefaultFaction",
            "Campaign.MainParty",
            "Campaign.PlayerEncounter",
            "Campaign.MapStateData",
            "Campaign._isMainPartyWaiting",
            "Campaign.LastTimeControlMode",
            "Campaign._cameraFollowParty",
            "Campaign.MapTrackerManager",            // what the player tracks on the map (1.5)
            "Campaign.IncidentManager",              // events shown to the player while travelling (1.5)
            "Campaign.PlayerDataForNavalAutoTravel", // the player's own sea voyage (1.5)

            // Object-manager bookkeeping, set locally by registration (the loader changes it).
            "MBObjectBase.IsRegistered",

            // A saved cache: the getter recomputes it from the member roster whenever the roster's
            // (unsaved) version changed, i.e. on each game's first read. The host's copy is stale
            // until someone there reads it, so comparing it only reported false desyncs (D21).
            "PartyBase._numberOfMenWithHorse",

            // Save-time artefact: campaign behaviors' data dumped for saving, consumed by the loader.
            "CampaignBehaviorDataStore._behaviorDict",

            // Every soldier of every battle, one by one, for the host's simulation: about half of all
            // traffic. Clients see losses in the parties' rosters and MapEventParty's totals. A live
            // battle (M4) must send its participants their soldiers itself.
            "MapEventParty._roster",

            // Host-only AI working state: clients never run the AI, so they never read these, and
            // they change almost every tick. (Bearing is derived on the client from the motion.)
            "MobileParty.Bearing",
            "MobileParty.NextTargetPosition",
            "MobileParty.StationaryStartTime",
            "MobilePartyAi._nextAiCheckTime",
            "MobilePartyAi.HourCounter",
            "MobileParty._pathMode",
            "MobileParty._pathLastPosition",
            "MobileParty._targetPosition",
            "Settlement.NearbyLandThreatIntensity",
            "Settlement.NearbyLandAllyIntensity",
            "Hero._passedTimeAtHomeSettlement",
            "PeriodicTicker`1.TickDebt",
            "PeriodicTicker`1.Index",
        };

        /// <summary>
        /// Carried continuously by the fast channel (HostReplicator): not swept, but included when an
        /// object is created on a client so it starts in the right place.
        /// </summary>
        private static readonly HashSet<string> FastChannel = new HashSet<string>
        {
            "MobileParty._position",
        };

        /// <summary>
        /// AI and bookkeeping values that change almost every tick but matter to a client only as
        /// their current value: sent at most every <see cref="VolatileInterval"/> seconds per object,
        /// always with the latest value (eventually consistent, never lost).
        /// </summary>
        private static readonly HashSet<string> Volatile = new HashSet<string>
        {
            "MobileParty._partyTradeGold",
            "Hero._health",
            "Hero._power",
            "HeroDeveloper._totalXp",
        };

        public const double VolatileInterval = 5.0;

        /// <summary>
        /// Replicated, but not compared by the desync check: display code on each client legitimately
        /// writes into them (e.g. name text objects get their variables set when shown).
        /// </summary>
        private static readonly HashSet<string> CheckExempt = new HashSet<string>
        {
            "TextObject.Attributes",
        };

        public static bool IsCheckExempt(string memberName) => CheckExempt.Contains(memberName);

        private static readonly HashSet<string> TypeNames = new HashSet<string>
        {
            "MapTimeTracker",    // fast channel
            "BehaviorSaveData",  // save-time artefact
            "MapStateData",      // the host's open game menu
            "PlayerEncounter",   // the host's current encounter
            "PlayerCaptivity",   // the host hero's captivity state
            "MapTrackerManager", "IncidentManager", "PlayerDataForNavalAutoTravel", // see LocalOnly
            "FlattenedTroopRoster", // see MapEventParty._roster
            "MBFastRandom",      // each game rolls its own dice
        };

        /// <summary>
        /// Campaign behaviors whose SyncData state is not replicated (BehaviorRecords): it belongs to
        /// "the player" of each game (UI, tutorial, statistics, offers and conversations with the
        /// player, the player's encounter, mission and formation settings), or it is host-only AI
        /// working state that changes all the time, or saving it has side effects.
        /// </summary>
        private static readonly HashSet<string> LocalBehaviors = new HashSet<string>
        {
            // the player's UI, tutorial, achievements, statistics
            "ViewDataTrackerCampaignBehavior", "StoryModeTutorialBoxCampaignBehavior", "TutorialPhaseCampaignBehavior",
            "AchievementsCampaignBehavior", "StatisticsCampaignBehavior", "DefaultNotificationsCampaignBehavior",
            // the player's encounters, captivity, missions, battles
            "EncounterGameMenuBehavior", "PlayerCaptivityCampaignBehavior", "SiegeAftermathCampaignBehavior",
            "PlayerArmyWaitBehavior", "HideoutCampaignBehavior", "ParleyCampaignBehavior", "PrisonBreakCampaignBehavior",
            "BattleWreckageCampaignBehavior", "ExecutionCampaignBehavior", "EmptyClanPartiesCampaignBehavior",
            "CheckpointCampaignBehavior", "OrderOfBattleCampaignBehavior", "ClanMemberRolesCampaignBehavior",
            // offers made to the player
            "MarriageOfferCampaignBehavior", "PeaceOfferCampaignBehavior", "RansomOfferCampaignBehavior",
            "VassalAndMercenaryOfferCampaignBehavior",
            // the player's conversations and what the player knows
            "TavernEmployeesCampaignBehavior", "BoardGameCampaignBehavior", "ArenaMasterCampaignBehavior",
            "LordConversationsCampaignBehavior", "LordDefectionCampaignBehavior", "RomanceCampaignBehavior",
            "PrisonerRecruitCampaignBehavior", "BanditInteractionsCampaignBehavior", "RetirementCampaignBehavior",
            "CompanionGrievanceBehavior", "PlayerTrackCompanionBehavior", "PlayerTownVisitCampaignBehavior",
            "TradeRumorsCampaignBehavior", "TradeSkillCampaignBehavior", "PerkResetCampaignBehavior",
            // the main hero's own body, the player's alleys
            "DynamicBodyCampaignBehavior", "AlleyCampaignBehavior",
            // host-only working state (map tracks are not shown on clients yet; weather cursor; healing remainders)
            "MapTracksCampaignBehavior", "MapWeatherCampaignBehavior", "PartyHealCampaignBehavior",
            // SyncData has side effects (integrity dump)
            "DumpIntegrityCampaignBehavior",
        };

        /// <summary>
        /// Single SyncData keys of replicated behaviors that belong to "the player" ("Behavior.key";
        /// a trailing * matches a prefix). Each game keeps its own value.
        /// </summary>
        private static readonly string[] LocalBehaviorKeys =
        {
            "WorkshopsCampaignBehavior._warehouseRosterPerSettlement", // the player's stash
            "CaravansCampaignBehavior._tradeRumorTakenCaravans", "CaravansCampaignBehavior._lootedCaravans",
            "CaravansCampaignBehavior._interactedCaravans",
            "VillagerCampaignBehavior._collectFoodWaitHoursProgress", "VillagerCampaignBehavior._collectVolunteerWaitHoursProgress",
            "VillagerCampaignBehavior._lootedVillagers", "VillagerCampaignBehavior._interactedVillagers",
            "PatrolPartiesCampaignBehavior._interactedPatrolParties",
            "VillageHostileActionCampaignBehavior._raiderPartyMapFaction", "VillageHostileActionCampaignBehavior._raidedVillage",
            // Remote players' Trade skill histories live on the host (D16); each client keeps its own.
            "CoopPlayersBehavior.mbmp_tradeHistory*",

            // Host-only AI working state: timers and memories only the AI reads. Whole dictionaries over
            // all settlements or parties that change every few seconds; clients never run the AI.
            "PoliticalStagnationAndBorderIncidentCampaignBehavior._lastUpdateTimePerSettlement",
            "NotablesCampaignBehavior._settlementPassedDaysForWeeklyTick",
            "VillagerCampaignBehavior._villageLastVillagerSendTime",
            "CaravansCampaignBehavior._caravanLastHomeTownVisitTime", "CaravansCampaignBehavior._tradeActionLogs",
            "PatrolPartiesCampaignBehavior._partyGenerationQueue", "PatrolPartiesCampaignBehavior._lastHomeSettlementVisitTimes",
            "PatrolPartiesCampaignBehavior._lastHomeSettlementVisitTimesCoastal",
        };

        public static bool IsLocalBehavior(string behaviorType) => LocalBehaviors.Contains(behaviorType);

        public static bool IsLocalBehaviorKey(string behaviorType, string key)
        {
            string name = behaviorType + "." + key;
            foreach (string rule in LocalBehaviorKeys)
            {
                if (rule.EndsWith("*") ? name.StartsWith(rule.Substring(0, rule.Length - 1), StringComparison.Ordinal) : name == rule) return true;
            }
            return false;
        }

        /// <summary>
        /// Start-up check: the rules are matched by name, so a rule for a renamed member or behavior
        /// would silently stop applying. Behavior keys are string constants of the behavior.
        /// </summary>
        public static void Verify()
        {
            Dictionary<string, Type> types = GameTypes();
            foreach (string rule in LocalOnly.Concat(FastChannel).Concat(Volatile).Concat(CheckExempt))
            {
                int dot = rule.LastIndexOf('.');
                bool found = types.TryGetValue(rule.Substring(0, dot), out Type type) &&
                             type.GetMember(rule.Substring(dot + 1), GameApi.Any | BindingFlags.DeclaredOnly).Length > 0;
                GameApi.Record("rule: member", rule, found);
            }
            foreach (string name in TypeNames) GameApi.Record("rule: type", name, types.ContainsKey(name));
            foreach (string name in LocalBehaviors) GameApi.Record("rule: behavior", name, types.ContainsKey(name));
            foreach (string rule in LocalBehaviorKeys)
            {
                int dot = rule.IndexOf('.');
                string key = rule.Substring(dot + 1);
                bool found = types.TryGetValue(rule.Substring(0, dot), out Type type) && Constants(type)
                    .Any(c => key.EndsWith("*") ? c.StartsWith(key.TrimEnd('*'), StringComparison.Ordinal) : c == key);
                GameApi.Record("rule: behavior key", rule, found);
            }
        }

        private static Dictionary<string, Type> GameTypes()
        {
            var types = new Dictionary<string, Type>();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name;
                if (name != "MbMultiplayer" && name != "SandBox" && name != "StoryMode" && !name.StartsWith("TaleWorlds.")) continue;
                foreach (Type type in AccessTools.GetTypesFromAssembly(assembly))
                {
                    // The campaign's own types win over namesakes elsewhere.
                    if (!types.ContainsKey(type.Name) || name == "TaleWorlds.CampaignSystem") types[type.Name] = type;
                }
            }
            return types;
        }

        /// <summary>String constants in a type's own methods (SyncData may hand its keys to a helper).</summary>
        private static IEnumerable<string> Constants(Type type) =>
            type.GetMethods(GameApi.Any | BindingFlags.DeclaredOnly).Where(m => m.GetMethodBody() != null)
                .SelectMany(m => PatchProcessor.ReadMethodBody(m)).Select(i => i.Value).OfType<string>();

        public static bool IsLocalOnly(string memberName) => LocalOnly.Contains(memberName);

        public static bool IsFastChannel(string memberName) => FastChannel.Contains(memberName);

        public static bool IsVolatile(string memberName) => Volatile.Contains(memberName);

        public static bool IsTypeExcluded(Type type) => TypeNames.Contains(type.Name);
    }
}

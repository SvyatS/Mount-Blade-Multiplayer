using System;
using System.Collections.Generic;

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

            "Game.PlayerTroop",
            "Campaign.PlayerDefaultFaction",
            "Campaign.MainParty",
            "Campaign.PlayerEncounter",
            "Campaign.MapStateData",
            "Campaign._isMainPartyWaiting",
            "Campaign.LastTimeControlMode",
            "Campaign._cameraFollowParty",

            // Object-manager bookkeeping, set locally by registration (the loader changes it).
            "MBObjectBase.IsRegistered",

            // A saved cache: the getter recomputes it from the member roster whenever the roster's
            // (unsaved) version changed, i.e. on each game's first read. The host's copy is stale
            // until someone there reads it, so comparing it only reported false desyncs (D21).
            "PartyBase._numberOfMenWithHorse",

            // Save-time artefact: campaign behaviors' data dumped for saving, consumed by the loader.
            "CampaignBehaviorDataStore._behaviorDict",

            // Host-only AI working state: clients never run the AI, so they never read these, and
            // they change almost every tick. (Bearing is derived on the client from the motion.)
            "MobileParty.Bearing",
            "MobileParty.NextTargetPosition",
            "MobileParty.StationaryStartTime",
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

        public static bool IsLocalOnly(string memberName) => LocalOnly.Contains(memberName);

        public static bool IsFastChannel(string memberName) => FastChannel.Contains(memberName);

        public static bool IsVolatile(string memberName) => Volatile.Contains(memberName);

        public static bool IsTypeExcluded(Type type) => TypeNames.Contains(type.Name);
    }
}

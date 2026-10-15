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

        public static bool IsLocalOnly(string memberName) => LocalOnly.Contains(memberName);

        public static bool IsFastChannel(string memberName) => FastChannel.Contains(memberName);

        public static bool IsVolatile(string memberName) => Volatile.Contains(memberName);

        public static bool IsTypeExcluded(Type type) => TypeNames.Contains(type.Name);
    }
}

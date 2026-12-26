using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.BattleWreckages;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.Library;
using TaleWorlds.ObjectSystem;
using TaleWorlds.SaveSystem.Definition;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Client side: gives objects created by the state channel the runtime presence the loader gives
    /// loaded objects, in the loader's order:
    ///   1. load initialization callbacks (after all fields are set; e.g. MBObjectBase.BeforeLoad →
    ///      OnBeforeLoad, which sets up non-saved members such as the party locator index);
    ///   2. PreAfterLoad for every new MBObjectBase (party component, path, AI);
    ///   3. IsReady + AfterLoad for every new MBObjectBase (settlement membership, caches);
    ///   4. map visuals for new mobile parties.
    /// Campaign events (MobilePartyCreated etc.) are deliberately not raised: campaign behaviors would
    /// react and change the client's world on their own.
    ///
    /// Also removes the runtime presence (locator entry, visual) of parties the host destroyed.
    /// </summary>
    [UsesGameApi]
    internal static class Materializer
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly Dictionary<Type, MethodInfo[]> Callbacks = new Dictionary<Type, MethodInfo[]>();

        public static void MaterializeNew(List<object> created)
        {
            if (created.Count == 0) return;

            foreach (object obj in created) RunCallbacks(obj);

            // Rosters register themselves in their load callbacks; the loader then computes their
            // cached stats (Campaign.CalculateCachedStatsOnLoad).
            Try(TroopRoster.CalculateCachedStatsOnLoad, created[0], "TroopRoster stats");
            Try(ItemRoster.CalculateCachedStatsOnLoad, created[0], "ItemRoster stats");

            foreach (object obj in created)
            {
                if (obj is MBObjectBase mb && !IsDestroyed(obj)) Try(() => mb.PreAfterLoadInternal(), obj, "PreAfterLoad");
            }
            foreach (object obj in created)
            {
                if (obj is MBObjectBase mb && !IsDestroyed(obj))
                {
                    mb.IsReady = true;
                    Try(() => mb.AfterLoadInternal(), obj, "AfterLoad");
                }
            }
            foreach (object obj in created)
            {
                if (obj is MobileParty party && party.IsActive && !NoVisuals)
                {
                    ModLog.Info($"[State] Visual + {party.StringId} ({party.Name}) at {party.Position.ToVec2()}");
                    Try(() => PartyVisuals.Add(party), obj, "visual");
                }
                else if (obj is BattleWreckage wreckage && !NoVisuals)
                {
                    Try(() => WreckageVisuals.Add(wreckage), obj, "visual");
                }
            }
        }

        /// <summary>
        /// A party the host created and destroyed within one frame arrives already destroyed
        /// (MobileParty.OnRemoveParty has taken its clan): it must not join clans and settlements.
        /// </summary>
        private static bool IsDestroyed(object obj) => obj is MobileParty party && !party.IsActive && party.ActualClan == null;

        /// <summary>MBMP_NO_PARTY_VISUALS=1: diagnostics switch to rule party visuals in or out of a crash.</summary>
        private static readonly bool NoVisuals = Environment.GetEnvironmentVariable("MBMP_NO_PARTY_VISUALS") == "1";

        private static readonly FieldInfo AttachedToField = GameApi.Field(typeof(MobileParty), "_attachedTo");
        private static readonly FieldInfo AttachedPartiesField = GameApi.Field(typeof(MobileParty), "_attachedParties");
        private static readonly PropertyInfo PartyLocator = GameApi.Property(typeof(Campaign), "MobilePartyLocator");
        private static readonly MethodInfo RemoveLocatable = GameApi.Method(PartyLocator?.PropertyType, "RemoveLocatable");

        /// <summary>
        /// Sets a party's MobileParty._attachedTo (the army leader it travels with) and keeps the
        /// leaders' non-saved lists of attached parties (MobileParty.AttachedParties) in step, as the
        /// loader does (MobileParty.OnBeforeLoad). The AttachedTo setter is not used: it also moves
        /// the party, joins it to the leader's battle and siege, and raises campaign events — all of
        /// which arrive from the host on their own.
        /// </summary>
        public static void Reattach(MobileParty party, MobileParty leader)
        {
            var old = (MobileParty)AttachedToField.GetValue(party);
            if (old == leader) return;
            Try(() =>
            {
                if (old != null) (AttachedPartiesField.GetValue(old) as MBList<MobileParty>)?.Remove(party);
                AttachedToField.SetValue(party, leader);
                if (leader != null)
                {
                    var list = AttachedPartiesField.GetValue(leader) as MBList<MobileParty>;
                    if (list == null) AttachedPartiesField.SetValue(leader, list = new MBList<MobileParty>());
                    if (!list.Contains(party)) list.Add(party);
                    leader.Party.SetVisualAsDirty();
                }
                old?.Party.SetVisualAsDirty();
                party.Party.SetVisualAsDirty();
            }, party, "attach");
        }

        /// <summary>Parties that left Campaign.MobileParties on the host lose their map presence here.</summary>
        public static void RemoveDestroyed(IEnumerable<MobileParty> removed)
        {
            foreach (MobileParty party in removed)
            {
                ModLog.Info($"[State] Visual - {party.StringId}");
                Try(() =>
                {
                    if (!NoVisuals) PartyVisuals.Remove(party);
                    RemoveLocatable.Invoke(PartyLocator.GetValue(Campaign.Current), new object[] { party });
                }, party, "remove");
            }
        }

        /// <summary>Battle sites that left Campaign.Wreckages on the host disappear from the map here.</summary>
        public static void RemoveDestroyed(IEnumerable<BattleWreckage> removed)
        {
            if (NoVisuals) return;
            foreach (BattleWreckage wreckage in removed) Try(() => WreckageVisuals.Remove(wreckage), wreckage, "remove");
        }

        /// <summary>
        /// Runs the type's load initialization callbacks. Those taking (MetaData[, ObjectLoadData])
        /// mostly create non-saved members (roster element lists, party caches, a hero's caravan list);
        /// their legacy-migration branches are guarded by the save version and do not run for a
        /// current-version world. They get an empty MetaData and a placeholder ObjectLoadData; a
        /// callback that reads the placeholder fails alone and is logged.
        /// </summary>
        private static void RunCallbacks(object obj)
        {
            foreach (MethodInfo callback in CallbacksFor(obj.GetType()))
            {
                ParameterInfo[] parameters = callback.GetParameters();
                var args = new object[parameters.Length];
                for (int i = 0; i < parameters.Length; i++)
                {
                    Type p = parameters[i].ParameterType;
                    if (p == typeof(TaleWorlds.SaveSystem.MetaData)) args[i] = EmptyMetaData;
                    else if (p.Name == "ObjectLoadData") args[i] = FormatterServices.GetUninitializedObject(p);
                }
                Try(() => callback.Invoke(obj, args), obj, obj.GetType().Name + "." + callback.Name);
            }
        }

        private static readonly TaleWorlds.SaveSystem.MetaData EmptyMetaData = new TaleWorlds.SaveSystem.MetaData();

        private static MethodInfo[] CallbacksFor(Type type)
        {
            if (Callbacks.TryGetValue(type, out MethodInfo[] methods)) return methods;
            TypeDefinition definition = SaveSystemAccess.GetClassDefinition(type);
            methods = definition == null ? new MethodInfo[0] : definition.InitializationCallbacks
                // Reads a legacy member of pre-1.3 saves unconditionally; nothing to migrate in a live object.
                .Where(m => !(m.DeclaringType == typeof(MobileParty) && m.Name == "OnLoad"))
                .ToArray();
            Callbacks[type] = methods;
            return methods;
        }

        private static readonly MethodInfo TroopRosterInitCache = GameApi.Method(typeof(TroopRoster), "InitializeCachedData");
        private static readonly MethodInfo ItemRosterCalculate = GameApi.Method(typeof(ItemRoster), "CalculateCachedStats");

        /// <summary>
        /// Rosters keep cached totals and a version number other caches key on; setting their saved
        /// fields directly bypasses both, so recompute and bump the version.
        /// </summary>
        public static void RefreshRoster(object obj)
        {
            switch (obj)
            {
                case TroopRoster troops:
                    Try(() => { TroopRosterInitCache.Invoke(troops, null); troops.UpdateVersion(); }, obj, "TroopRoster refresh");
                    break;
                case ItemRoster items:
                    Try(() => { ItemRosterCalculate.Invoke(items, null); items.UpdateVersion(); }, obj, "ItemRoster refresh");
                    break;
            }
        }

        /// <summary>Roster element arrays are containers: a count change alone never touches the roster object.</summary>
        public static void RefreshAllPartyRosters()
        {
            foreach (MobileParty party in MobileParty.All)
            {
                if (party.Party == null) continue;
                RefreshRoster(party.MemberRoster);
                RefreshRoster(party.PrisonRoster);
                RefreshRoster(party.ItemRoster);
            }
        }

        private static int _errors;

        private static void Try(Action action, object target, string step)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                if (_errors++ < 30) ModLog.Error($"[State] Materialize {step} failed for {target.GetType().Name} {(target as MBObjectBase)?.StringId}", inner);
            }
        }

        /// <summary>
        /// SandBox.View's visuals of battle sites (1.5). The game adds and removes them on campaign
        /// events, which are not raised on a client.
        /// </summary>
        [UsesGameApi]
        private static class WreckageVisuals
        {
            private static readonly Type ManagerType = GameApi.Type("SandBox.View.Map.Managers.BattleWreckagesVisualManager");
            private static readonly MethodInfo Created = GameApi.Method(ManagerType, "OnBattleWreckageCreated");
            private static readonly MethodInfo Destroyed = GameApi.Method(ManagerType, "OnBattleWreckageDestroyed");
            private static readonly PropertyInfo Current = GameApi.Property(ManagerType, "Current");

            public static void Add(BattleWreckage wreckage) => Call(Created, wreckage);

            public static void Remove(BattleWreckage wreckage) => Call(Destroyed, wreckage);

            private static void Call(MethodInfo method, BattleWreckage wreckage)
            {
                object manager = Current?.GetValue(null);
                if (manager != null) method.Invoke(manager, new object[] { wreckage });
            }
        }

        /// <summary>SandBox.View's MobilePartyVisualManager, reached by reflection (no compile-time reference).</summary>
        [UsesGameApi]
        private static class PartyVisuals
        {
            private static readonly Type ManagerType = GameApi.Type("SandBox.View.Map.Managers.MobilePartyVisualManager");
            private static readonly MethodInfo _add = GameApi.Method(ManagerType, "AddNewPartyVisualForParty");
            private static readonly MethodInfo _remove = GameApi.Method(ManagerType, "RemovePartyVisualForParty");
            private static readonly PropertyInfo Current = GameApi.Property(ManagerType, "Current");

            private static object Manager() => Current?.GetValue(null);

            public static void Add(MobileParty party)
            {
                object manager = Manager();
                if (manager != null) _add.Invoke(manager, new object[] { party, false });
            }

            public static void Remove(MobileParty party)
            {
                object manager = Manager();
                if (manager != null) _remove.Invoke(manager, new object[] { party });
            }
        }
    }
}

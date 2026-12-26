using MbMultiplayer.Diagnostics;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.CraftingSystem;
using TaleWorlds.Core;
using TaleWorlds.Localization;
using TaleWorlds.ObjectSystem;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Client side: objects defined by the game's data files (items, troops, crafting pieces...). A save
    /// holds only those the world referred to when it was made, and only their identity; the rest of them
    /// comes from the XML files. So when the host's world first refers to another one, it must become the
    /// object this game already loaded, not a new empty one (D23).
    /// </summary>
    [UsesGameApi]
    internal static class GameObjects
    {
        private static readonly FieldInfo TypeRecords = GameApi.Field(typeof(MBObjectManager), "ObjectTypeRecords");
        private const string ByIdName = "_registeredObjectsWithGuid";
        private const string RecordClassName = "ObjectClass";
        private static readonly Type RecordInterface = GameApi.Type("TaleWorlds.ObjectSystem.MBObjectManager+IObjectTypeRecord");
        private static readonly PropertyInfo RecordClass = GameApi.Property(RecordInterface, RecordClassName);
        private static readonly MethodInfo RecordGet = GameApi.Method(RecordInterface, "GetMBObject", typeof(string));
        // Checked for one type; read below through the record's own closed type.
        private static readonly FieldInfo ById = GameApi.Field(
            GameApi.Type("TaleWorlds.ObjectSystem.MBObjectManager+ObjectTypeRecord`1")?.MakeGenericType(typeof(ItemObject)), ByIdName);

        private static object RecordOf(Type type)
        {
            foreach (object record in (IEnumerable)TypeRecords.GetValue(MBObjectManager.Instance))
            {
                if ((Type)RecordClass.GetValue(record) == type) return record;
            }
            return null;
        }

        /// <summary>The object of exactly this type this game knows under the id, or null.</summary>
        public static MBObjectBase Find(Type type, string stringId)
        {
            object record = string.IsNullOrEmpty(stringId) ? null : RecordOf(type);
            return record == null ? null : (MBObjectBase)RecordGet.Invoke(record, new object[] { stringId });
        }

        /// <summary>
        /// Gives an object the host's MBGUID. Both games number data-file objects on their own, so another
        /// object the host has not mentioned yet may hold it here: that one takes the number freed.
        /// The manager's index follows: missions find weapons by it (WeaponData.WeaponKind).
        /// </summary>
        public static void SetId(MBObjectBase obj, MBGUID id)
        {
            MBGUID old = obj.Id;
            if (old == id) return;
            object record = RecordOf(obj.GetType());
            var byId = record?.GetType().GetField(ByIdName, GameApi.Any)?.GetValue(record) as IDictionary;
            if (byId == null)
            {
                obj.Id = id;
                return;
            }
            var holder = byId[id] as MBObjectBase;
            bool registered = ReferenceEquals(byId[old], obj);
            if (registered) byId.Remove(old);
            if (holder != null)
            {
                byId.Remove(id);
                // A new object has no number to give in exchange: the holder gets one no game will reach.
                holder.Id = registered ? old : FreeId(byId, id);
                byId[holder.Id] = holder;
            }
            obj.Id = id;
            // A new object is registered by its load callback (MBObjectBase.BeforeLoad), a known one here.
            if (registered) byId[id] = obj;
        }

        private static MBGUID FreeId(IDictionary byId, MBGUID like)
        {
            uint sub = MaxSubId;
            while (byId.Contains(new MBGUID(like.GetTypeIndex(), sub))) sub--;
            return new MBGUID(like.GetTypeIndex(), sub);
        }

        private const uint MaxSubId = 0x3FFFFFF;

        // ---- weapons made in a smithy: not in the data files, built from their design ----

        private static readonly FieldInfo CraftedItems = GameApi.Field(typeof(CraftingCampaignBehavior), "_craftedItemDictionary");
        private static readonly FieldInfo OrderData = GameApi.Field(typeof(CraftingOrder), "_preCraftedWeaponDesignItemData");
        private static readonly FieldInfo OrderDesign = GameApi.Field(typeof(CraftingOrder), "_weaponDesignTemplate");
        private static readonly Type DataType = GameApi.Type("TaleWorlds.CampaignSystem.CampaignBehaviors.CraftingCampaignBehavior+CraftedItemInitializationData");
        private static readonly FieldInfo DataDesign = GameApi.Field(DataType, "CraftedData");
        private static readonly FieldInfo DataName = GameApi.Field(DataType, "ItemName");
        private static readonly FieldInfo DataCulture = GameApi.Field(DataType, "Culture");

        private static readonly List<ItemObject> Unfinished = new List<ItemObject>();
        private static int _errors;

        public static void Reset() => Unfinished.Clear();

        /// <summary>
        /// Completes the weapons among the new objects, as the loader does
        /// (CraftingCampaignBehavior.OnBeforeNonReadyObjectsDeleted). The design of a weapon a player made
        /// is behavior state, which may arrive a few seconds after the weapon; until then it waits.
        /// </summary>
        public static void FinishCrafted(List<object> created)
        {
            foreach (object obj in created)
            {
                if (obj is ItemObject item && item.Name == null) Unfinished.Add(item);
            }
            foreach (object obj in created)
            {
                if (obj is CraftingOrder order && order.PreCraftedWeaponDesignItem is ItemObject item && item.Name == null)
                {
                    Build(item, OrderDesign.GetValue(order) as WeaponDesign, OrderData.GetValue(order), false);
                }
            }
            if (Unfinished.Count == 0) return;
            var crafting = Campaign.Current?.GetCampaignBehavior<CraftingCampaignBehavior>();
            if (crafting != null && CraftedItems.GetValue(crafting) is IDictionary designs)
            {
                foreach (ItemObject item in Unfinished)
                {
                    object data = item.Name == null ? designs[item] : null;
                    if (data != null) Build(item, DataDesign.GetValue(data) as WeaponDesign, data, true);
                }
            }
            Unfinished.RemoveAll(i => i.Name != null);
            // Screens that list an item without a name crash, so leave a trace of one that stays so.
            foreach (ItemObject item in Unfinished)
            {
                if (item.IsReady) ModLog.Info($"[State] Item {item.StringId} waits for its design");
                item.IsReady = false;
            }
        }

        private static void Build(ItemObject item, WeaponDesign design, object data, bool byPlayer)
        {
            try
            {
                if (design == null || data == null) return;
                Crafting.InitializePreCraftedWeaponOnLoad(item, design, (TextObject)DataName.GetValue(data), (CultureObject)DataCulture.GetValue(data));
                if (byPlayer) ItemObject.InitAsPlayerCraftedItem(ref item);
                item.IsReady = true;
            }
            catch (Exception ex)
            {
                if (_errors++ < 20) ModLog.Error($"[State] Building the crafted weapon {item.StringId} failed", ex);
            }
        }
    }
}

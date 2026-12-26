using MbMultiplayer.Diagnostics;
using HarmonyLib;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.Core;

namespace MbMultiplayer.Trade
{
    /// <summary>
    /// Host side: the Trade skill's purchase history per player. The game keeps one history
    /// (TradeSkillCampaignBehavior.ItemsTradeData: what the player bought and at what average price)
    /// and pays Trade XP for the profit of selling those items. In co-op every player has their own:
    /// the host's stays in the behavior, a remote player's is kept in CoopPlayersBehavior and swapped
    /// in while the behavior handles that player's exchange.
    /// </summary>
    [UsesGameApi]
    internal static class PlayerTradeHistory
    {
        private static readonly FieldInfo History = GameApi.Field(typeof(TradeSkillCampaignBehavior), "ItemsTradeData");
        private static readonly MethodInfo OnExchange = GameApi.Method(typeof(TradeSkillCampaignBehavior), "PlayerInventoryUpdated");

        /// <summary>
        /// The Trade skill's handling of an exchange by <paramref name="player"/>: their own purchase
        /// history; the profit's XP goes to "the player's" party, so run it inside PlayerContext.
        /// </summary>
        public static void Record(Hero player, List<(ItemRosterElement, int)> purchased, List<(ItemRosterElement, int)> sold, bool isTrading)
        {
            var behavior = Campaign.Current.GetCampaignBehavior<TradeSkillCampaignBehavior>();
            CoopPlayersBehavior players = CoopPlayersBehavior.Current;
            if (behavior == null || players == null || History == null || OnExchange == null)
            {
                ModLog.Error("[Trade] Trade skill bookkeeping is unavailable (game version?)");
                return;
            }

            object own = players.TradeHistoryOf(player.StringId, () => Activator.CreateInstance(History.FieldType));
            object shared = History.GetValue(behavior);
            History.SetValue(behavior, own);
            try
            {
                OnExchange.Invoke(behavior, new object[] { purchased, sold, isTrading });
            }
            finally
            {
                History.SetValue(behavior, shared);
            }
        }
    }
}

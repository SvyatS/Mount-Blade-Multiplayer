using MbMultiplayer.Diagnostics;
using System;
using System.Reflection;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.Core;

namespace MbMultiplayer.Trade
{
    /// <summary>
    /// The exact state of an item roster, to put it back as it was: replication addresses the element
    /// array by identity, and a roster that grows gets a new one, so the original array returns too.
    /// </summary>
    [UsesGameApi]
    internal sealed class ItemRosterState
    {
        private static readonly FieldInfo RosterData = GameApi.Field(typeof(ItemRoster), "_data");
        private static readonly FieldInfo RosterCount = GameApi.Field(typeof(ItemRoster), "_count");
        private static readonly MethodInfo RosterStats = GameApi.Method(typeof(ItemRoster), "CalculateCachedStats");

        private readonly ItemRoster _roster;
        private readonly ItemRosterElement[] _array;
        private readonly ItemRosterElement[] _contents;
        private readonly int _count;

        public ItemRosterState(ItemRoster roster)
        {
            _roster = roster;
            _array = (ItemRosterElement[])RosterData.GetValue(roster);
            _contents = (ItemRosterElement[])_array?.Clone();
            _count = (int)RosterCount.GetValue(roster);
        }

        public void Restore()
        {
            if (_array != null) Array.Copy(_contents, _array, _contents.Length);
            RosterData.SetValue(_roster, _array);
            RosterCount.SetValue(_roster, _count);
            RosterStats.Invoke(_roster, null);
            _roster.UpdateVersion(); // weight caches compare versions
        }
    }
}

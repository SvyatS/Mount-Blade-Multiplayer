using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Results of one test scenario, in the log lines scripts/run-scenario.ps1 reads:
    ///   [Dev] {name} CHECK PASS|FAIL: what (details)
    ///   [Dev] SCENARIO {name} finished: n passed, m failed
    /// MBMP_QUIT_WHEN_DONE=1: the client quits a few seconds after its scenario, and the host once its
    /// last player has left.
    /// </summary>
    internal sealed class DevChecks
    {
        private readonly string _name;
        private int _passed, _failed;
        private bool _finished;

        public DevChecks(string name) => _name = name;

        public bool Check(string what, bool ok, string details)
        {
            if (ok) _passed++;
            else _failed++;
            ModLog.Info($"[Dev] {_name} CHECK {(ok ? "PASS" : "FAIL")}: {what} ({details})");
            return ok;
        }

        /// <summary>
        /// Every item the world refers to has its definition (D23): one without crashes the game's
        /// screens far from the cause.
        /// </summary>
        private void CheckItems()
        {
            var empty = MobileParty.All.Select(p => p.ItemRoster).Concat(Settlement.All.Select(s => s.ItemRoster))
                .Where(r => r != null).SelectMany(r => r)
                .Select(e => e.EquipmentElement.Item)
                .Concat(Campaign.Current.GetCampaignBehavior<CraftingCampaignBehavior>().CraftingOrders.Values
                    .SelectMany(o => o.Slots.Concat(o.CustomOrders)).Where(o => o != null).Select(o => o.PreCraftedWeaponDesignItem))
                .Where(i => i == null || i.Name == null || i.ItemCategory == null)
                .Select(i => i?.StringId ?? "null").Distinct().ToList();
            Check("items have definitions", empty.Count == 0, $"{empty.Count} without: {string.Join(", ", empty.Take(10))}");
        }

        /// <summary>Reports once; further calls do nothing.</summary>
        public void Finish()
        {
            if (_finished) return;
            _finished = true;
            CheckItems();
            ModLog.Info($"[Dev] {_name}: state channel: {Session.CoopSession.ClientStateStats}");
            ModLog.Info($"[Dev] SCENARIO {_name} finished: {_passed} passed, {_failed} failed");
            DevAutomation.QuitSoon("scenario finished");
        }
    }
}

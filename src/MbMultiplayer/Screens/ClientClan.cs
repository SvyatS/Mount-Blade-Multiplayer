using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Screens
{
    /// <summary>
    /// Client side of the clan screen (M2.6d, M2.6e): each order goes to the host (HostClan) instead of
    /// changing the client's world (ClanScreenPatches). The open screen is refreshed once the host's
    /// changes have arrived.
    /// </summary>
    internal static class ClientClan
    {
        private const double SettleSeconds = 0.7;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly Dictionary<MobileParty, int> Limits = new Dictionary<MobileParty, int>();
        private static double _sendLimitsAt = -1, _refreshAt = -1;
        private static WeakReference<ClanManagementVM> _screen;
        private static Action<IMessage> _send;
        private static uint _sequence;

        /// <summary>The host's answer to the last order (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            LastResult = null;
            Limits.Clear();
            _sendLimitsAt = _refreshAt = -1;
        }

        public static void Send(ClanOrder order, Hero hero = null, string targetId = "", int value = 0, string text = "")
        {
            var command = new ClanCommand { Sequence = ++_sequence, Order = order, HeroId = hero?.StringId ?? "", TargetId = targetId ?? "", Value = value, Text = text };
            ModLog.Info($"[Clan] -> host: {command}");
            _send?.Invoke(command);
        }

        /// <summary>The slider reports every step: only where it stops matters.</summary>
        public static void SetWageLimit(MobileParty party, int limit)
        {
            // Building the screen writes the limits it has just read.
            if (BuildingScreen || limit == party.PaymentLimit && !Limits.ContainsKey(party)) return;
            Limits[party] = limit;
            _sendLimitsAt = Clock.Elapsed.TotalSeconds + SettleSeconds;
        }

        /// <summary>The clan screen last shown (tests).</summary>
        public static ClanManagementVM Screen => _screen != null && _screen.TryGetTarget(out ClanManagementVM screen) ? screen : null;

        public static bool BuildingScreen;

        public static void OnScreen(ClanManagementVM screen) => _screen = new WeakReference<ClanManagementVM>(screen);

        public static void Tick()
        {
            double now = Clock.Elapsed.TotalSeconds;
            if (_sendLimitsAt >= 0 && now >= _sendLimitsAt)
            {
                _sendLimitsAt = -1;
                foreach (KeyValuePair<MobileParty, int> l in Limits.ToList()) Send(ClanOrder.WageLimit, targetId: l.Key.StringId, value: l.Value);
                Limits.Clear();
            }
            if (_refreshAt < 0 || now < _refreshAt || Limits.Count > 0) return;
            _refreshAt = -1;
            if (!(GameStateManager.Current?.ActiveState is ClanState) || _screen == null || !_screen.TryGetTarget(out ClanManagementVM screen)) return;
            screen.RefreshCategoryValues();
            screen.RefreshValues();
        }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            _refreshAt = Math.Max(_refreshAt, Clock.Elapsed.TotalSeconds + SettleSeconds);
            ModLog.Info($"[Clan] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the order: " + result.Error));
        }
    }
}

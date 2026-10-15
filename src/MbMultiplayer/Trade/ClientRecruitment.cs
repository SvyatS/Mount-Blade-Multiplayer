using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using System;
using System.Linq;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.GameMenu.Recruitment;
using TaleWorlds.Library;

namespace MbMultiplayer.Trade
{
    /// <summary>
    /// Client side of the recruitment screen (M2.5c). The screen itself only reads the world; its Done
    /// (RecruitmentVM.OnDone) would empty the notables' slots, add the troops and take the gold. On a
    /// client it sends the chosen slots to the host instead (HostRecruitment), and the hired troops
    /// arrive through replication.
    /// </summary>
    internal static class ClientRecruitment
    {
        private static Action<IMessage> _send;
        private static uint _sequence;

        public static void Attach(Action<IMessage> send) => _send = send;

        /// <summary>The host's answer to the last command (diagnostics and tests).</summary>
        public static CommandResult LastResult { get; private set; }

        /// <summary>Replaces RecruitmentVM.OnDone on a client.</summary>
        public static void Done(RecruitmentVM screen)
        {
            Settlement settlement = MobileParty.MainParty?.CurrentSettlement;
            var command = new RecruitCommand
            {
                Sequence = ++_sequence,
                SettlementId = settlement?.StringId ?? "",
                Volunteers = screen.TroopsInCart
                    .Select(t => new Volunteer { NotableId = t.Owner.OwnerHero.StringId, Index = (byte)t.Index, TroopId = t.Character.StringId })
                    .ToList(),
            };
            screen.Deactivate();
            if (command.Volunteers.Count == 0) return;
            ModLog.Info($"[Recruit] -> host: {command}");
            _send?.Invoke(command);
        }

        public static void OnResult(CommandResult result)
        {
            LastResult = result;
            ModLog.Info($"[Recruit] <- host: {result}");
            if (!result.Applied) InformationManager.DisplayMessage(new InformationMessage("The host did not accept the recruitment: " + result.Error));
            else if (result.Error.Length > 0) InformationManager.DisplayMessage(new InformationMessage("Some volunteers were no longer available."));
        }
    }
}

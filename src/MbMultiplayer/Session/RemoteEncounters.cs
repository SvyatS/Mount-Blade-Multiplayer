using MbMultiplayer.Core.Commands;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.ComponentInterfaces;
using TaleWorlds.CampaignSystem.Map;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: encounters of remote players' parties (M2.5). The host does only what changes the
    /// world — the party enters or leaves the settlement; the client shows the settlement's menu
    /// (ClientEncounters).
    ///
    /// So far: towns, castles and villages the player may fully enter (the game's own access rules,
    /// evaluated as that player). Anything else still starts no encounter: the party stops outside.
    /// </summary>
    internal static class RemoteEncounters
    {
        private static int _logged, _nearLogged;

        /// <summary>From the encounter check of a remote party (instead of the game's encounter).</summary>
        public static void Handle(MobileParty party, float dt)
        {
            if (!party.IsActive || party.CurrentSettlement != null || party.MapEvent != null) return;
            if (party.ShortTermBehavior == AiBehavior.EngageParty)
            {
                HandleParty(party, dt);
                return;
            }
            if (party.ShortTermBehavior != AiBehavior.GoToSettlement) return;
            IInteractablePoint target = party.Ai.AiBehaviorInteractable;
            // ShortTermTargetSettlement reads a cache the game does not fill for every party.
            Settlement settlement = (target as PartyBase)?.Settlement ?? party.TargetSettlement;
            if (settlement == null || target == null) return;
            if (!target.CanPartyInteract(party, dt))
            {
                if (party.Position.DistanceSquared(settlement.GatePosition) < 1f && _nearLogged++ < 5)
                {
                    Log($"{party.StringId} at the gate of {settlement.StringId} but cannot interact yet (target {target.GetType().Name})");
                }
                return;
            }

            string refusal = CanEnter(party, settlement);
            if (refusal == null)
            {
                EnterSettlementAction.ApplyForParty(party, settlement);
                Log($"{party.StringId} entered {settlement.StringId}");
            }
            else
            {
                Log($"{party.StringId} stays outside {settlement.StringId}: {refusal}");
                // The player sees the gate menu, as the game shows it to a party it keeps outside.
                if (settlement.IsTown || settlement.IsCastle)
                {
                    CoopSession.SendToHero(party.LeaderHero, new PartyMeeting { Kind = MeetingKind.Gate, TargetId = settlement.StringId });
                }
            }
            // In the settlement the player is in its menu; outside, the party waits at the gate.
            party.SetMoveModeHold();
        }

        /// <summary>The party caught up with the party it was sent to: a meeting, if one is possible (RemoteMeetings).</summary>
        private static void HandleParty(MobileParty party, float dt)
        {
            if (RemoteMeetings.TargetOf(party) != null || RemoteBattles.IsChoosing(party)) return;
            MobileParty target = party.ShortTermTargetParty;
            IInteractablePoint interactable = party.Ai.AiBehaviorInteractable;
            if (target == null || interactable == null || !interactable.CanPartyInteract(party, dt)) return;

            bool hostile = FactionManager.IsAtWarAgainstFaction(party.MapFaction, target.MapFaction);
            string refusal = hostile ? RemoteBattles.Start(party, target, playerAttacks: true) : RemoteMeetings.CannotMeet(party, target);
            if (hostile && refusal == null) return;
            if (refusal == null)
            {
                RemoteMeetings.Start(party, target);
            }
            else if (_refusedLogged++ < 20)
            {
                // Followed, but not met: other meetings come later.
                Log($"{party.StringId} reached {target.StringId}, no meeting: {refusal}");
            }
        }

        private static int _refusedLogged;

        /// <summary>Test hook (host): keep remote parties out of castles, to see the gate menu.</summary>
        private static readonly bool DenyCastles = System.Environment.GetEnvironmentVariable("MBMP_DENY_CASTLES") == "1";

        private static string CanEnter(MobileParty party, Settlement settlement)
        {
            if (!settlement.IsTown && !settlement.IsCastle && !settlement.IsVillage) return "not a town, castle or village";
            if (settlement.IsUnderSiege || settlement.IsUnderRaid || settlement.Party.MapEvent != null) return "under attack";
            if (FactionManager.IsAtWarAgainstFaction(party.MapFaction, settlement.MapFaction)) return "hostile";
            if (DenyCastles && settlement.IsCastle) return "castles denied for testing (MBMP_DENY_CASTLES)";

            SettlementAccessModel.AccessDetails access;
            PlayerContext.Scope scope = PlayerContext.Enter(party.LeaderHero);
            try
            {
                Campaign.Current.Models.SettlementAccessModel.CanMainHeroEnterSettlement(settlement, out access);
            }
            finally
            {
                PlayerContext.Exit(scope);
            }
            return access.AccessLevel == SettlementAccessModel.AccessLevel.FullAccess
                ? null
                : $"access {access.AccessLevel} ({access.AccessLimitationReason})";
        }

        /// <summary>A settlement order from the party's player. Returns an error, or null when applied.</summary>
        public static string Apply(MobileParty party, SettlementCommand command)
        {
            Settlement settlement = party.CurrentSettlement;
            if (settlement == null) return "the party is not in a settlement";
            if (settlement.StringId != command.SettlementId) return $"the party is in {settlement.StringId}";

            switch (command.Kind)
            {
                case SettlementCommandKind.Leave:
                    // As the menu's Leave does for the main party.
                    party.Position = settlement.GatePosition;
                    LeaveSettlementAction.ApplyForParty(party);
                    party.SetMoveModeHold();
                    Log($"{party.StringId} left {settlement.StringId}");
                    return null;
                default:
                    return "unknown command";
            }
        }

        private static void Log(string text)
        {
            if (_logged++ < 200) ModLog.Info("[Encounters] " + text);
        }
    }
}

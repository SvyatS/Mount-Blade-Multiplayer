using MbMultiplayer.Session;
using System;
using System.Diagnostics;
using System.Linq;
using Helpers;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Conversation;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Test of campaign behavior state replication (D20), driven by environment variables:
    ///   MBMP_DEV_BEHAVIORS=1 (host): 20 s after a remote player is in the game, the player registry
    ///     (CoopPlayersBehavior, SyncData state) gets a made-up player playing the host's hero; 60 s
    ///     later it is removed again. The remote player's hero is also told to die of old age, which must
    ///     not work until players can choose an heir (R8). Then the host leaves its menu and talks to a
    ///     lord: the world must go on meanwhile and the lord must wait (R9).
    ///   MBMP_CLIENT_BEHAVIORS=1 (client): the made-up player appears in and disappears from the
    ///     client's registry; at the end, the behavior desync check found nothing it could not repair.
    ///     Results: "[Dev] Behaviors CHECK".
    /// </summary>
    internal static class DevBehaviorScenario
    {
        private const string Ghost = "mbmp-dev-ghost";
        private static readonly bool HostSetup = Environment.GetEnvironmentVariable("MBMP_DEV_BEHAVIORS") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_BEHAVIORS") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static double _hostSince = -1, _start = -1, _at;
        private static int _hostStep, _step;
        private static CampaignTime _startTime;

        public static void Tick()
        {
            if (HostSetup && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0) TickHost();
            if (!Enabled || !CoopSession.IsClientInGame || Campaign.Current == null) return;
            double t = Clock.Elapsed.TotalSeconds;
            if (_start < 0) _start = _at = t;
            if (_startTime == CampaignTime.Zero && t >= _start + 5) _startTime = CampaignTime.Now; // the host's clock arrives first
            try
            {
                TickClient(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Behaviors: step {_step} failed", ex);
                _step = 99;
            }
            if (_step == 99) Checks.Finish();
        }

        private static void TickHost()
        {
            double t = Clock.Elapsed.TotalSeconds;
            if (_hostSince < 0) _hostSince = t;
            if (_hostStep == 0 && t >= _hostSince + 20)
            {
                _hostStep = 1;
                CoopPlayersBehavior.Current.Assign(Ghost, Hero.MainHero);
                foreach (Hero hero in Hero.AllAliveHeroes.Where(RemotePlayers.IsRemoteHero).ToList())
                {
                    TaleWorlds.CampaignSystem.Actions.KillCharacterAction.ApplyByOldAge(hero);
                    if (hero.IsAlive) ModLog.Info($"[Dev] Behaviors: {hero.StringId} was told to die and lives");
                    else ModLog.Error($"[Dev] Behaviors: remote player's hero {hero.StringId} died");
                }
            }
            else if (_hostStep == 1 && t >= _hostSince + 80)
            {
                _hostStep = 2;
                CoopPlayersBehavior.Current.Forget(Ghost);
            }
            else if (_hostStep >= 2) TickHostTalk(t);
        }

        private static MobileParty _lord;
        private static CampaignVec2 _lordAt;
        private static CampaignTime _talkSince;
        private static double _talkAt;

        /// <summary>The host's own conversation (R9): the clock runs, the lord stays. A failure is an ERROR line.</summary>
        private static void TickHostTalk(double t)
        {
            ConversationManager conversation = Campaign.Current.ConversationManager;
            switch (_hostStep)
            {
                case 2 when t >= _hostSince + 85:
                    _hostStep = 3;
                    _talkAt = t;
                    if (PlayerEncounter.Current != null) PlayerEncounter.Finish();
                    break;
                case 3 when t >= _talkAt + 2:
                    _hostStep = 4;
                    _talkAt = t;
                    _lord = MobileParty.All.Where(p => RemoteMeetings.CannotMeet(MobileParty.MainParty, p) == null && p.IsLordParty)
                        .OrderBy(p => p.Position.DistanceSquared(MobileParty.MainParty.Position)).First();
                    _lord.Position = NavigationHelper.FindReachablePointAroundPosition(MobileParty.MainParty.Position, MobileParty.NavigationType.Default, 2f, 1f);
                    EncounterManager.StartPartyEncounter(MobileParty.MainParty.Party, _lord.Party);
                    break;
                case 4 when t >= _talkAt + 3:
                    _hostStep = 5;
                    _talkAt = t;
                    _lordAt = _lord.Position;
                    _talkSince = CampaignTime.Now;
                    if (!conversation.IsConversationInProgress || !HostEncounter.IsHeld(_lord)) ModLog.Error($"[Dev] Behaviors: the host does not talk to {_lord.StringId}");
                    break;
                case 5 when t >= _talkAt + 10:
                    _hostStep = 6;
                    _talkAt = t;
                    double hours = (CampaignTime.Now - _talkSince).ToHours;
                    float moved = _lord.Position.Distance(_lordAt);
                    string talk = $"{hours:F1} hours in 10 s, {_lord.StringId} moved {moved:F2}, talking {conversation.IsConversationInProgress}";
                    if (hours < 1 || moved > 0.1f || !conversation.IsConversationInProgress) ModLog.Error("[Dev] Behaviors: the host's conversation: " + talk);
                    else ModLog.Info("[Dev] Behaviors: the world goes on while the host talks: " + talk);
                    conversation.EndConversation();
                    if (PlayerEncounter.Current != null) PlayerEncounter.Finish();
                    break;
                case 6 when t >= _talkAt + 3:
                    _hostStep = 7;
                    if (HostEncounter.IsHeld(_lord) || _lord.Ai.DoNotMakeNewDecisions) ModLog.Error($"[Dev] Behaviors: {_lord.StringId} is still held");
                    else ModLog.Info($"[Dev] Behaviors: {_lord.StringId} goes on, {_lord.DefaultBehavior}");
                    break;
            }
        }

        private static void TickClient(double t)
        {
            Hero ghost = CoopPlayersBehavior.Current.FindHero(Ghost);
            switch (_step)
            {
                case 0:
                    if (ghost != null)
                    {
                        Check("registry: player added on the host appears", ghost.StringId != Hero.MainHero.StringId, $"{Ghost} -> {ghost.StringId} after {t - _at:F0} s");
                        Next(t);
                    }
                    else if (t >= _at + 90)
                    {
                        Fail("registry: player added on the host appears", "not within 90 s");
                        _step = 2;
                    }
                    break;
                case 1:
                    if (ghost == null)
                    {
                        Check("registry: player removed on the host disappears", true, $"after {t - _at:F0} s");
                        Check("the player's hero survived old age", Hero.MainHero.IsAlive && Clan.PlayerClan.Leader == Hero.MainHero, $"{Hero.MainHero.StringId}: {Hero.MainHero.HeroState}");
                        Next(t);
                    }
                    else if (t >= _at + 90)
                    {
                        Fail("registry: player removed on the host disappears", "not within 90 s");
                        Next(t);
                    }
                    break;
                case 2:
                    // Every behavior has been compared a few times by now (each one every 30 s).
                    if (t < _at + 60) break;
                    Check("the clock runs while the host is in a menu", (CampaignTime.Now - _startTime).ToHours > 12, $"{(CampaignTime.Now - _startTime).ToHours:F1} hours");
                    var state = CoopSession.ClientStateChannel;
                    Check("behavior state: loaded without errors", state != null && state.BehaviorLoads > 0 && state.BehaviorErrors == 0, state?.BehaviorStats ?? "no state channel");
                    Check("behavior state: compared with the host", state != null && state.BehaviorChecks > 0, state?.BehaviorStats ?? "no state channel");
                    ModLog.Info($"[Dev] Behaviors: state channel: {CoopSession.ClientStateStats}");
                    _step = 99;
                    break;
            }
        }

        private static void Next(double t)
        {
            _step++;
            _at = t;
        }

        private static readonly DevChecks Checks = new DevChecks("Behaviors");

        private static void Check(string what, bool ok, string details) => Checks.Check(what, ok, details);

        private static void Fail(string what, string details) => Check(what, false, details);
    }
}

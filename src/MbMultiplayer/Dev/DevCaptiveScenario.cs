using MbMultiplayer.Session;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Library;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Captivity of a remote player (R21, D29):
    ///   MBMP_DEV_CAPTIVE=1 (host): the nearest bandits take the player prisoner before the client joins;
    ///     then a ransom offer; after the release a second captivity that ends by the time limit.
    ///   MBMP_CLIENT_CAPTIVE=1 (client): joins as a prisoner, pays the ransom, walks away, is captured in
    ///     the running game and waits for the escape. Results: "[Dev] Captive CHECK".
    /// </summary>
    internal static class DevCaptiveScenario
    {
        private static readonly bool HostSide = Environment.GetEnvironmentVariable("MBMP_DEV_CAPTIVE") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_CAPTIVE") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly DevChecks Checks = new DevChecks("Captive");

        private static int _hostStep, _step;
        private static double _hostAt, _start = -1, _at, _nextLog;
        private static int _gold, _paid;
        private static PartyBase _captor;
        private static CampaignVec2 _from;

        private static string Menu => Campaign.Current.CurrentMenuContext?.GameMenu?.StringId;

        public static void Tick()
        {
            if (Campaign.Current == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (HostSide && CoopSession.Role == CoopRole.Host) TickHost(now);
            if (!Enabled || !CoopSession.IsClientInGame || MobileParty.MainParty == null) return;
            if (_start < 0) _start = now;
            double t = now - _start;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Captive: step {_step} failed", ex);
                _step = 99;
            }
            if (_step == 99) Checks.Finish();
            if (now >= _nextLog)
            {
                _nextLog = now + 10;
                ModLog.Info($"[Dev] Captive t={t:F0}s step {_step}: prisoner {Hero.MainHero.IsPrisoner} of {Hero.MainHero.PartyBelongedToAsPrisoner?.Id ?? "-"}, " +
                            $"menu {Menu ?? "-"}, party active {MobileParty.MainParty.IsActive}, leader {MobileParty.MainParty.LeaderHero?.StringId ?? "-"}");
            }
        }

        // ------------------------------------------------------------ host

        private static void TickHost(double now)
        {
            // The registry knows the returning player before they connect.
            Hero hero = CoopPlayersBehavior.Current?.RemotePlayerHeroes().FirstOrDefault();
            if (hero == null || !RemotePlayers.IsRemoteHero(hero)) return;
            bool inGame = CoopSession.PlayersInGame > 0;
            switch (_hostStep)
            {
                case 0:
                    GiveGoldAction.ApplyBetweenCharacters(null, hero, 20000, disableNotification: true);
                    Capture(hero);
                    HostNext(now);
                    break;
                case 1 when !inGame:
                    _hostAt = now;
                    break;
                case 1 when now >= _hostAt + 15:
                    if (hero.IsPrisoner) RemoteCaptivity.OfferNow(hero);
                    HostNext(now);
                    break;
                case 2 when hero.IsPrisoner:
                    _hostAt = now;
                    break;
                case 2 when now >= _hostAt + 25:
                    Capture(hero);
                    HostNext(now);
                    break;
                case 3 when now >= _hostAt + 10:
                    ModLog.Info("[Dev] Captive: eight days in captivity have passed");
                    hero.CaptivityStartTime = CampaignTime.Now - CampaignTime.Days(8f);
                    HostNext(now);
                    break;
            }
        }

        private static void HostNext(double now)
        {
            _hostStep++;
            _hostAt = now;
        }

        private static void Capture(Hero hero)
        {
            MobileParty party = RemoteCaptivity.PartyOf(hero);
            MobileParty captor = MobileParty.All.Where(p => p.IsActive && p.IsBandit && p.MapEvent == null && p.CurrentSettlement == null && p.MemberRoster.TotalManCount > 0)
                .OrderBy(p => p.Position.DistanceSquared(party.Position)).First();
            ModLog.Info($"[Dev] Captive: {captor.StringId} takes {hero.StringId}");
            TakePrisonerAction.Apply(captor.Party, hero);
        }

        // ------------------------------------------------------------ client

        private static void Step(double t)
        {
            MobileParty party = MobileParty.MainParty;
            Hero hero = Hero.MainHero;
            switch (_step)
            {
                // 1. Joined as a prisoner.
                case 0 when t >= 5:
                    _captor = hero.PartyBelongedToAsPrisoner;
                    Checks.Check("joined as a prisoner", hero.IsPrisoner && _captor != null && !party.IsActive, $"captor {_captor?.Id ?? "-"}, party active {party.IsActive}");
                    Checks.Check("waiting menu", Menu == "prisoner_wait", Menu ?? "-");
                    Checks.Check("camera on the captors", Campaign.Current.CameraFollowParty == _captor, Campaign.Current.CameraFollowParty?.Id ?? "-");
                    Next(t);
                    break;

                // 2. The ransom.
                case 1 when ClientCaptivity.OfferedRansom > 0 && InformationManager.IsAnyInquiryActive():
                    Checks.Check("party is where the captors are", party.Position.Distance(_captor.Position) < 1f, $"{party.Position.Distance(_captor.Position):F2} away");
                    _gold = hero.Gold;
                    _paid = ClientCaptivity.OfferedRansom;
                    InformationManager.HideInquiry();
                    ClientCaptivity.Accept();
                    Next(t);
                    break;
                case 1 when t >= _at + 60:
                    Checks.Check("ransom offered", false, "no offer in 60 s");
                    _step = 99;
                    break;
                case 2 when Free(hero, party) && t >= _at + 5:
                    Checks.Check("ransomed: leads the party", party.LeaderHero == hero && hero.PartyBelongedTo == party && party.MemberRoster.Contains(hero.CharacterObject), party.LeaderHero?.StringId ?? "-");
                    // The clan's daily balance may fall between the two readings.
                    Checks.Check("ransomed: gold", Math.Abs(_gold - _paid - hero.Gold) <= 200, $"{hero.Gold} vs {_gold} - {_paid}");
                    Checks.Check("ransomed: no menu, own camera", Menu == null && Campaign.Current.CameraFollowParty == party.Party, $"menu {Menu ?? "-"}");
                    Checks.Check("ransomed: not in the captors' prison", !_captor.PrisonRoster.Contains(hero.CharacterObject), _captor.Id);
                    _from = party.Position;
                    party.SetMoveGoToPoint(new CampaignVec2(party.Position.ToVec2() + new Vec2(3f, 3f), true), MobileParty.NavigationType.Default);
                    Next(t);
                    break;
                case 2 when t >= _at + 60:
                    Checks.Check("ransomed", false, $"prisoner {hero.IsPrisoner}, active {party.IsActive}");
                    _step = 99;
                    break;
                case 3 when t >= _at + 10:
                    Checks.Check("walks again", party.Position.Distance(_from) > 0.3f, $"{party.Position.Distance(_from):F2} from the start");
                    Next(t);
                    break;

                // 3. Captured in the running game; escapes at the time limit.
                case 4 when hero.IsPrisoner && ClientCaptivity.Captor != null && Menu == "prisoner_wait":
                    Next(t); // one event, several batches: judge the settled state
                    break;
                case 5 when t >= _at + 2:
                    Checks.Check("captured in the game", !party.IsActive && party.LeaderHero == null, hero.PartyBelongedToAsPrisoner?.Id ?? "-");
                    Next(t);
                    break;
                case 4 when t >= _at + 90:
                    Checks.Check("captured in the game", false, $"prisoner {hero.IsPrisoner}, menu {Menu ?? "-"}");
                    _step = 99;
                    break;
                case 6 when Free(hero, party) && t >= _at + 5:
                    Checks.Check("escaped", party.LeaderHero == hero && Menu == null, $"after {t - _at:F0} s, state {hero.HeroState}");
                    _step = 99;
                    break;
                case 6 when t >= _at + 60:
                    Checks.Check("escaped", false, $"prisoner {hero.IsPrisoner}, active {party.IsActive}");
                    _step = 99;
                    break;
            }
        }

        private static bool Free(Hero hero, MobileParty party) => !hero.IsPrisoner && party.IsActive && ClientCaptivity.Captor == null;

        private static void Next(double t)
        {
            _step++;
            _at = t;
        }
    }
}

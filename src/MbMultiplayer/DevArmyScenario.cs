using HarmonyLib;
using MbMultiplayer.Armies;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.ViewModelCollection.ArmyManagement;
using TaleWorlds.Library;

namespace MbMultiplayer
{
    /// <summary>
    /// M2.1b test, driven by environment variables:
    ///   MBMP_DEV_ARMY=1 (host): once a remote player is in the game, their clan joins the kingdom of
    ///     the nearest town (if it has none) and gets 1000 influence — what an army needs.
    ///   MBMP_CLIENT_ARMY=1 (client): through the army management screen's own view model — create an
    ///     army of the two nearest eligible lords, wait for them to join the formation, move, wait for
    ///     cohesion to drop and boost it, release one lord, disband — checking after each step that
    ///     the army, its parties and the influence are what the host reported. Results: "[Dev] Army CHECK".
    /// </summary>
    internal static class DevArmyScenario
    {
        private static readonly bool HostSetup = Environment.GetEnvironmentVariable("MBMP_DEV_ARMY") == "1";
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MBMP_CLIENT_ARMY") == "1";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static bool _hostDone;
        private static int _step;
        private static double _start = -1, _at, _nextLog;
        private static int _passed, _failed;
        private static float _influence;
        private static uint _sentSequence;
        private static readonly List<MobileParty> _called = new List<MobileParty>();
        private static MobileParty _released;
        private static float _cohesion;

        private static MobileParty Party => MobileParty.MainParty;

        public static void Tick()
        {
            if (HostSetup && !_hostDone && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0) SetUpHost();
            if (!Enabled || !CoopSession.IsClientInGame || Party == null || Campaign.Current == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (_start < 0) _start = now;
            double t = now - _start;
            try
            {
                Step(t);
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Dev] Army: step {_step} failed", ex);
                _step = 99;
            }
            if (now >= _nextLog && _step > 0 && _step < 99)
            {
                _nextLog = now + 10;
                Army army = Party.Army;
                ModLog.Info($"[Dev] Army t={t:F0}s step {_step}: army {army?.Name?.ToString() ?? "-"}, parties {army?.Parties.Count ?? 0}, " +
                            $"attached {Party.AttachedParties.Count}, cohesion {army?.Cohesion ?? 0:F1}, influence {Clan.PlayerClan.Influence:F1}; " +
                            string.Join(", ", _called.Select(p => $"{p.StringId} {Math.Sqrt(p.Position.DistanceSquared(Party.Position)):F1} away, " +
                                $"{p.DefaultBehavior}/{p.ShortTermBehavior} -> {p.TargetParty?.StringId ?? p.TargetSettlement?.StringId ?? "-"}, " +
                                $"in {p.CurrentSettlement?.StringId ?? "-"}, attached to {p.AttachedTo?.StringId ?? "-"}")));
            }
        }

        private static void SetUpHost()
        {
            _hostDone = true;
            foreach (Hero hero in CoopPlayersBehavior.Current.RemotePlayerHeroes())
            {
                Clan clan = hero.Clan;
                MobileParty party = hero.PartyBelongedTo;
                if (clan == null || party == null) continue;
                if (clan.Kingdom == null)
                {
                    Kingdom kingdom = Settlement.All.Where(s => s.IsTown && s.MapFaction is Kingdom)
                        .OrderBy(s => s.GatePosition.DistanceSquared(party.Position)).First().MapFaction as Kingdom;
                    ChangeKingdomAction.ApplyByJoinToKingdom(clan, kingdom, default, showNotification: false);
                    ModLog.Info($"[Dev] Army: {clan.StringId} joined {kingdom.StringId}");
                }
                ChangeClanInfluenceAction.Apply(clan, 1000f - clan.Influence);
                ModLog.Info($"[Dev] Army: {clan.StringId} has {clan.Influence:F0} influence, kingdom {clan.Kingdom?.StringId}");
                CoopSession.Touch(new object[] { clan, party });
            }
        }

        private static void Step(double t)
        {
            switch (_step)
            {
                case 0 when t >= 5 && Clan.PlayerClan.Kingdom != null && Clan.PlayerClan.Influence >= 300:
                    Create(t);
                    break;
                case 0 when t >= 90:
                    Fail("kingdom and influence", $"kingdom {Clan.PlayerClan.Kingdom?.StringId ?? "-"}, influence {Clan.PlayerClan.Influence:F0} (host needs MBMP_DEV_ARMY=1)");
                    _step = 99;
                    break;

                // 1. The army exists with both lords and the influence was paid.
                case 1 when Answered(t, out CommandResult result):
                {
                    Army army = Party.Army;
                    Check("created: applied", result.Applied, result.ToString());
                    Check("created: own army", army != null && army.LeaderParty == Party, army?.LeaderParty?.StringId ?? "no army");
                    Check("created: lords called", army != null && _called.All(p => p.Army == army && army.Parties.Contains(p)),
                          string.Join(", ", _called.Select(p => $"{p.StringId} in {p.Army?.LeaderParty?.StringId ?? "-"}")));
                    Check("created: influence", Math.Abs(Clan.PlayerClan.Influence - (_influence - result.Total)) < 1f && result.Total > 0,
                          $"{Clan.PlayerClan.Influence:F1} vs {_influence:F1} - {result.Total}");
                    Next(t);
                    break;
                }

                // 2. A called lord reaches the leader and joins the formation (the leader's attached parties).
                case 2 when _called.Any(p => p.AttachedTo == Party):
                {
                    MobileParty joined = _called.First(p => p.AttachedTo == Party);
                    Check("joined: attached parties cache", Party.AttachedParties.Contains(joined), $"{joined.StringId}; leader lists [{string.Join(", ", Party.AttachedParties.Select(p => p.StringId))}]");
                    var target = new CampaignVec2(Party.Position.ToVec2() + new Vec2(3f, 3f), true);
                    ModLog.Info($"[Dev] Army: {joined.StringId} joined after {t - _at:F0}s; leader goes to {target.X:F1},{target.Y:F1}");
                    Party.SetMoveGoToPoint(target, MobileParty.NavigationType.Default);
                    Next(t);
                    break;
                }
                case 2 when t >= _at + 240:
                    Fail("joined", "no lord joined the formation in 240 s");
                    Next(t);
                    break;

                // 3. The formation travels together.
                case 3 when t >= _at + 20:
                {
                    var attached = _called.Where(p => p.AttachedTo == Party).ToList();
                    Check("moved: formation kept", attached.Count > 0 && attached.All(p => p.Position.DistanceSquared(Party.Position) < 4f),
                          string.Join(", ", attached.Select(p => $"{p.StringId} {Math.Sqrt(p.Position.DistanceSquared(Party.Position)):F2} away")));
                    _cohesion = Party.Army?.Cohesion ?? 0;
                    Next(t);
                    break;
                }

                // 4. Cohesion drops by the player's rules; buy it back.
                case 4 when Party.Army != null && Party.Army.Cohesion <= 89f:
                {
                    ModLog.Info($"[Dev] Army: cohesion {_cohesion:F1} -> {Party.Army.Cohesion:F1} in {t - _at:F0}s, daily change {Party.Army.DailyCohesionChange:F2}");
                    var screen = Open();
                    Check("boost: possible", screen.CanBoostCohesion, $"cohesion {screen.Cohesion}, new {screen.NewCohesion}");
                    screen.ExecuteBoostCohesionManual();
                    _cohesion = Party.Army.Cohesion;
                    Confirm(screen, t);
                    break;
                }
                case 4 when t >= _at + 180:
                    Fail("cohesion drop", $"cohesion still {Party.Army?.Cohesion:F1} after 180 s");
                    _step = 6;
                    _at = t;
                    break;
                case 5 when Answered(t, out CommandResult result):
                    Check("boost: applied", result.Applied && result.Total > 0, result.ToString());
                    Check("boost: cohesion", Party.Army != null && Party.Army.Cohesion >= _cohesion + 9f, $"{Party.Army?.Cohesion:F1} vs {_cohesion:F1} + 10");
                    Check("boost: influence", Math.Abs(Clan.PlayerClan.Influence - (_influence - result.Total)) < 1f, $"{Clan.PlayerClan.Influence:F1} vs {_influence:F1} - {result.Total}");
                    Next(t);
                    break;

                // 6. Release one lord.
                case 6 when t >= _at + 3:
                {
                    var screen = Open();
                    ArmyManagementItemVM item = screen.PartiesInCart.FirstOrDefault(i => i.Party != Party);
                    _released = item?.Party;
                    if (item == null)
                    {
                        Fail("release", "nobody to release");
                        _step = 99;
                        break;
                    }
                    item.ExecuteAction(); // in the cart: takes it out
                    ModLog.Info($"[Dev] Army: release {_released.StringId}");
                    Confirm(screen, t);
                    break;
                }
                case 7 when Answered(t, out CommandResult result):
                    Check("released: applied", result.Applied, result.ToString());
                    Check("released: out of the army", _released.Army == null && _released.AttachedTo == null && !Party.AttachedParties.Contains(_released),
                          $"army {_released.Army?.LeaderParty?.StringId ?? "-"}, attached to {_released.AttachedTo?.StringId ?? "-"}");
                    Next(t);
                    break;

                // 8. Disband (the screen's own path: everything out of the cart, then Done).
                case 8 when t >= _at + 3:
                {
                    if (Party.Army == null)
                    {
                        ModLog.Info("[Dev] Army: the army is already gone (the host disbanded it with one party left)");
                        _step = 10;
                        break;
                    }
                    var screen = Open();
                    _influence = Clan.PlayerClan.Influence;
                    _sentSequence = ClientArmy.LastSequence + 1;
                    ModLog.Info("[Dev] Army: disband");
                    Traverse.Create(screen).Method("DisbandArmy").GetValue();
                    Check("disband: sent", ClientArmy.LastSequence == _sentSequence, $"#{ClientArmy.LastSequence}");
                    _step = 9;
                    _at = t;
                    break;
                }
                case 9 when Answered(t, out CommandResult result):
                    Check("disbanded: applied", result.Applied, result.ToString());
                    Check("disbanded: no army", Party.Army == null, Party.Army?.Name?.ToString());
                    Check("disbanded: lords free", _called.All(p => p.Army == null && p.AttachedTo == null),
                          string.Join(", ", _called.Select(p => $"{p.StringId} army {p.Army?.LeaderParty?.StringId ?? "-"}")));
                    Check("disbanded: influence kept", Math.Abs(Clan.PlayerClan.Influence - _influence) < 1f, $"{Clan.PlayerClan.Influence:F1} vs {_influence:F1}");
                    _step = 10;
                    break;
                case 10:
                    ModLog.Info($"[Dev] Army: done, {_passed} passed, {_failed} failed");
                    _step = 99;
                    break;
            }
        }

        private static void Create(double t)
        {
            ArmyManagementVM screen = Open();
            List<ArmyManagementItemVM> eligible = screen.PartyList.Where(i => i.IsEligible && !i.IsInCart)
                .OrderBy(i => i.Party.Position.DistanceSquared(Party.Position)).ToList();
            ModLog.Info($"[Dev] Army: {screen.PartyList.Count} parties listed, {eligible.Count} eligible; nearest " +
                        string.Join(", ", eligible.Take(5).Select(i => $"{i.Party.StringId} cost {i.Cost} {Math.Sqrt(i.Party.Position.DistanceSquared(Party.Position)):F1} away")));
            if (eligible.Count == 0)
            {
                Fail("create", "no eligible lord");
                _step = 99;
                return;
            }
            foreach (ArmyManagementItemVM item in eligible.Take(2))
            {
                item.ExecuteAction();
                _called.Add(item.Party);
            }
            Check("create: screen allows it", screen.CanConfirm && screen.CanCreateArmy, $"confirm {screen.CanConfirm}, create {screen.CanCreateArmy}, cost {screen.TotalCost}");
            Confirm(screen, t);
        }

        private static bool _closed;

        private static ArmyManagementVM Open()
        {
            _closed = false;
            return new ArmyManagementVM(() => _closed = true);
        }

        private static void Confirm(ArmyManagementVM screen, double t)
        {
            _influence = Clan.PlayerClan.Influence;
            _sentSequence = ClientArmy.LastSequence + 1;
            screen.ExecuteDone();
            Check("screen closed", _closed, _closed ? "closed" : "the screen's close callback was not called");
            Check("command sent", ClientArmy.LastSequence == _sentSequence, $"#{ClientArmy.LastSequence}");
            Next(t);
        }

        /// <summary>The host answered the last command and replication had a moment to deliver its effects.</summary>
        private static bool Answered(double t, out CommandResult result)
        {
            result = ClientArmy.LastResult;
            if (result == null || result.Sequence != _sentSequence)
            {
                if (t >= _at + 30)
                {
                    Fail("host answer", $"no answer to #{_sentSequence} within 30 s");
                    _step = 99;
                }
                return false;
            }
            return t >= _at + 3;
        }

        private static void Next(double t)
        {
            _step++;
            _at = t;
        }

        private static void Check(string what, bool ok, string details)
        {
            if (ok) _passed++;
            else _failed++;
            ModLog.Info($"[Dev] Army CHECK {(ok ? "PASS" : "FAIL")}: {what} ({details})");
        }

        private static void Fail(string what, string details) => Check(what, false, details);
    }
}

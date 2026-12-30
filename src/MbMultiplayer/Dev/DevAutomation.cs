using MbMultiplayer.Session;
using MbMultiplayer.Spikes;
using SandBox;
using System;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MbMultiplayer.Dev
{
    /// <summary>
    /// Helpers for unattended test runs, driven by environment variables:
    ///   MBMP_AUTOLOAD=saveName  load that save as soon as the main menu is active (single player).
    ///   MBMP_HOST=saveName      host a co-op session from that save.
    ///   MBMP_JOIN=ip[:port]     join a co-op session; retries while the host is still starting.
    /// </summary>
    internal static class DevAutomation
    {
        private static readonly string AutoLoadSave = Environment.GetEnvironmentVariable("MBMP_AUTOLOAD");
        private static readonly string HostSave = Environment.GetEnvironmentVariable("MBMP_HOST");
        private static readonly string JoinAddress = Environment.GetEnvironmentVariable("MBMP_JOIN");

        private const int MaxJoinAttempts = 12;
        private static readonly TimeSpan JoinRetryDelay = TimeSpan.FromSeconds(5);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static bool _done;
        private static int _joinAttempts;
        private static TimeSpan _nextJoin = TimeSpan.Zero;

        private static readonly string SaveAsAfterJoin = Environment.GetEnvironmentVariable("MBMP_SAVE_AS");
        private static readonly bool TrySaveAsClient = Environment.GetEnvironmentVariable("MBMP_TRY_SAVE") == "1";
        private static bool _inGameActionsDone;

        // MBMP_QUIT_AFTER=seconds: graceful exit for automated test runs. Killing the process makes
        // the next launch stop at the "Safe Mode" prompt.
        private static readonly float QuitAfterSeconds =
            float.TryParse(Environment.GetEnvironmentVariable("MBMP_QUIT_AFTER"), out float s) ? s : -1f;
        private static float _runSeconds;
        private static bool _quitRequested;

        private static readonly bool QuitWhenDone = Environment.GetEnvironmentVariable("MBMP_QUIT_WHEN_DONE") == "1";
        private static double _quitAt = -1;
        private static bool _hadPlayers;

        /// <summary>MBMP_QUIT_WHEN_DONE=1: quits in a few seconds (the last replication and log lines still arrive).</summary>
        public static void QuitSoon(string reason)
        {
            if (!QuitWhenDone || _quitAt >= 0) return;
            _quitAt = _runSeconds + 5;
            ModLog.Info($"[Dev] Quitting in 5 s: {reason}");
        }

        public static void OnMainMenu()
        {
            if (!LoopbackNetworkSpike.IsEnabled) LoopbackNetworkSpike.TryStart();
        }

        public static void OnUnload() => LoopbackNetworkSpike.Stop();

        private static bool _listsChecked;

        /// <summary>The host's lists are kept by the game itself: a difference is a wrong rule in DerivedLists.</summary>
        private static void CheckDerivedLists()
        {
            _listsChecked = true;
            if (TaleWorlds.CampaignSystem.Campaign.Current == null) return;
            System.Collections.Generic.List<string> found = Replication.State.DerivedLists.Differences();
            ModLog.Info($"[Dev] Derived lists: {found.Count} differ from the game's own");
            foreach (string difference in found.Take(30)) ModLog.Error("[Dev] Derived list: " + difference);
        }

        public static void Tick(float dt)
        {
            _runSeconds += dt;
            if (CoopSession.PlayersInGame > 0) _hadPlayers = true;
            else if (_hadPlayers)
            {
                if (!_listsChecked) CheckDerivedLists();
                QuitSoon("the last player left");
            }
            bool timeUp = QuitAfterSeconds > 0 && _runSeconds >= QuitAfterSeconds;
            if (!_quitRequested && (timeUp || _quitAt >= 0 && _runSeconds >= _quitAt))
            {
                _quitRequested = true;
                if (timeUp) ModLog.Info($"MBMP_QUIT_AFTER reached ({QuitAfterSeconds}s), quitting");
                TaleWorlds.Engine.Utilities.QuitGame();
            }
            LoopbackNetworkSpike.Tick();
            TickInGame();
            NetworkBattleSpike.Tick(dt);
            if (_done || !(GameStateManager.Current?.ActiveState is InitialState)) return;

            try
            {
                if (AutoLoadSave != null)
                {
                    _done = true;
                    var save = FindSave(AutoLoadSave);
                    if (save == null) return;
                    // Bypass SandBoxSaveHelper.TryLoadSave: its compatibility prompts would block an unattended run.
                    ModLog.Info($"[Dev] Autoload: loading '{save.Name}'");
                    MBGameManager.StartNewGame(new SandBoxGameManager(MBSaveLoad.LoadSaveGameData(save.Name)));
                }
                else if (HostSave != null)
                {
                    _done = true;
                    var save = FindSave(HostSave);
                    if (save != null) CoopSession.HostFromSave(save, skipCompatibilityPrompts: true);
                }
                else if (JoinAddress != null && CoopSession.Role == CoopRole.None && Clock.Elapsed >= _nextJoin)
                {
                    if (++_joinAttempts > MaxJoinAttempts)
                    {
                        _done = true;
                        ModLog.Error("[Dev] Join: giving up");
                        return;
                    }
                    if (!CoopSession.TryParseAddress(JoinAddress, out string host, out int port))
                    {
                        _done = true;
                        ModLog.Error($"[Dev] Join: bad address '{JoinAddress}'");
                        return;
                    }
                    ModLog.Info($"[Dev] Join attempt {_joinAttempts} to {host}:{port}");
                    _nextJoin = Clock.Elapsed + JoinRetryDelay;
                    CoopSession.Join(host, port);
                }
            }
            catch (Exception ex)
            {
                _done = true;
                ModLog.Error("[Dev] Automation failed", ex);
            }
        }

        /// <summary>
        ///   MBMP_SAVE_AS=name  host: save the campaign under that name once a player is in the game.
        ///   MBMP_TRY_SAVE=1    client: attempt a quick save once in the game (must be blocked).
        /// </summary>
        /// <summary>MBMP_HOST_TIME=play|fast: keep the host's clock running (menus would otherwise stop it).</summary>
        private static readonly string HostTime = Environment.GetEnvironmentVariable("MBMP_HOST_TIME");

        private static void ForceHostTime()
        {
            var campaign = TaleWorlds.CampaignSystem.Campaign.Current;
            if (HostTime == null || campaign == null || CoopSession.Role != CoopRole.Host || CoopSession.PlayersInGame == 0) return;
            campaign.SetTimeControlModeLock(false);
            campaign.TimeControlMode = HostTime == "fast"
                ? TaleWorlds.CampaignSystem.CampaignTimeControlMode.UnstoppableFastForward
                : TaleWorlds.CampaignSystem.CampaignTimeControlMode.UnstoppablePlay;
        }

        /// <summary>
        /// MBMP_CLIENT_MOVE=1 (client): exercises M2.3 and M2.5 through the same calls the UI makes —
        /// go to the nearest other town, wait for its menu, choose Leave, chase a moving party, go to a
        /// point, hold — and logs the main party's progress.
        /// </summary>
        private static readonly bool ClientMove = Environment.GetEnvironmentVariable("MBMP_CLIENT_MOVE") == "1";
        private static double _moveStart = -1, _nextMoveLog, _stepAt;
        private static int _moveStep;
        private static readonly DevChecks MoveChecks = new DevChecks("Move");
        private static TaleWorlds.CampaignSystem.CampaignVec2 _movePoint, _pausedAt;
        private static int _pause;
        private static float _chaseDistance; private static float _chaseClosest = float.MaxValue;
        private static TaleWorlds.CampaignSystem.CampaignVec2? _holdAt;

        private static string CurrentMenu => TaleWorlds.CampaignSystem.Campaign.Current.CurrentMenuContext?.GameMenu?.StringId;
        private static TaleWorlds.CampaignSystem.Settlements.Settlement _moveTown;
        private static TaleWorlds.CampaignSystem.Party.MobileParty _moveTarget;

        private static void TickClientMove()
        {
            if (!ClientMove || !CoopSession.IsClientInGame || !Commands.ClientCommands.IsAttached) return;
            var party = TaleWorlds.CampaignSystem.Party.MobileParty.MainParty;
            if (party == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (_moveStart < 0) _moveStart = now;
            double t = now - _moveStart;

            if (_moveStep == 0 && t >= 5)
            {
                _moveStep = 1;
                _moveTown = TaleWorlds.CampaignSystem.Settlements.Settlement.All
                    .Where(s => s.IsTown && s.GatePosition.DistanceSquared(party.Position) > 9f)
                    .OrderBy(s => s.GatePosition.DistanceSquared(party.Position))
                    .FirstOrDefault();
                ModLog.Info($"[Dev] Move: go to {_moveTown?.StringId} ({_moveTown?.Name}), {Math.Sqrt(_moveTown?.GatePosition.DistanceSquared(party.Position) ?? 0):F1} away");
                if (_moveTown != null) party.SetMoveGoToSettlement(_moveTown, TaleWorlds.CampaignSystem.Party.MobileParty.NavigationType.Default, false);
            }
            // R9: a window opened on the way stops the party; closed, the party goes on to the town by itself.
            else if (_moveStep == 1 && _pause < 3 && party.CurrentSettlement == null && t >= 7 + _pause * 3)
            {
                if (_pause == 0)
                {
                    TaleWorlds.Library.InformationManager.ShowInquiry(new TaleWorlds.Library.InquiryData("Test", "A window on the way", true, false, "OK", "", null, null));
                }
                else if (_pause == 1) _pausedAt = party.Position;
                else
                {
                    MoveChecks.Check("waits while a window is open", party.Position.Distance(_pausedAt) < 0.1f, $"moved {party.Position.Distance(_pausedAt):F2} in 3 s");
                    TaleWorlds.Library.InformationManager.HideInquiry();
                }
                _pause++;
            }
            else if (_moveStep == 1 && party.CurrentSettlement == _moveTown && CurrentMenu == "town")
            {
                _moveStep = 10;
                _stepAt = t;
                ModLog.Info($"[Dev] Move: in {party.CurrentSettlement.StringId}, menu '{CurrentMenu}' with options " +
                            string.Join(", ", TaleWorlds.CampaignSystem.Campaign.Current.CurrentMenuContext.GameMenu.MenuOptions
                                .Select(o => $"{o.IdString}{(o.IsEnabled ? "" : "(off)")}")));
                MoveChecks.Check("town entered, its menu open", true, _moveTown.StringId);
            }
            else if (_moveStep == 1 && t >= 240)
            {
                _moveStep = 11;
                _stepAt = t;
                MoveChecks.Check("town entered, its menu open", false, $"no town menu after {t:F0}s (settlement {party.CurrentSettlement?.StringId ?? "-"}, menu {CurrentMenu ?? "-"}");
            }
            else if (_moveStep == 10 && t >= _stepAt + 10)
            {
                // Choose Leave like the player would: the option's own consequence.
                _moveStep = 11;
                _stepAt = t;
                var context = TaleWorlds.CampaignSystem.Campaign.Current.CurrentMenuContext;
                var leave = context?.GameMenu.MenuOptions.FirstOrDefault(o => o.IdString == "town_leave");
                ModLog.Info($"[Dev] Move: choose {leave?.IdString ?? "<no leave option>"}");
                leave?.RunConsequence(context);
            }
            else if (_moveStep == 11 && party.CurrentSettlement == null && t >= _stepAt + 2)
            {
                // A moving target needs the host's AI ticks to be followed.
                _moveStep = 2;
                _stepAt = t;
                MoveChecks.Check("left the town", CurrentMenu == null, $"menu {CurrentMenu ?? "-"}");
                _moveTarget = TaleWorlds.CampaignSystem.Party.MobileParty.All
                    .Where(p => p != party && p.IsActive && p.CurrentSettlement == null && p.IsMoving && p.Speed < party.Speed * 0.9f && (p.IsVillager || p.IsCaravan || p.IsLordParty))
                    .OrderBy(p => p.Position.DistanceSquared(party.Position))
                    .FirstOrDefault();
                ModLog.Info($"[Dev] Move: engage {_moveTarget?.StringId} ({_moveTarget?.Name}), speed {_moveTarget?.Speed:F2}, own {party.Speed:F2}");
                if (_moveTarget != null) _chaseDistance = _moveTarget.Position.Distance(party.Position);
                if (_moveTarget != null) party.SetMoveEngageParty(_moveTarget, TaleWorlds.CampaignSystem.Party.MobileParty.NavigationType.Default);
            }
            else if (_moveStep == 2 && t < _stepAt + 30)
            {
                // Both may start at the same gate: count only once the target had time to get away.
                if (_moveTarget != null && t >= _stepAt + 10) _chaseClosest = Math.Min(_chaseClosest, _moveTarget.Position.Distance(party.Position));
            }
            else if (_moveStep == 2)
            {
                _moveStep = 3;
                if (_moveTarget != null)
                {
                    float left = _moveTarget.Position.Distance(party.Position);
                    MoveChecks.Check("followed a moving party", !_moveTarget.IsActive || _chaseClosest < 3f || left < _chaseDistance, $"{_chaseDistance:F1} -> {left:F1}, closest {_chaseClosest:F1} from {_moveTarget.StringId}");
                }
                var target = new TaleWorlds.CampaignSystem.CampaignVec2(party.Position.ToVec2() + new TaleWorlds.Library.Vec2(4f, 4f), true);
                _movePoint = target;
                ModLog.Info($"[Dev] Move: go to point {target.X:F1},{target.Y:F1}");
                party.SetMoveGoToPoint(target, TaleWorlds.CampaignSystem.Party.MobileParty.NavigationType.Default);
            }
            else if (_moveStep == 3 && t >= _stepAt + 45)
            {
                _moveStep = 4;
                _stepAt = t;
                // The point may lie off the walkable map; then the party stops as near as it can.
                MoveChecks.Check("went towards the point", party.Position.Distance(_movePoint) < 5f, $"{party.Position.Distance(_movePoint):F2} away");
                ModLog.Info("[Dev] Move: hold");
                party.SetMoveModeHold();
                _holdAt = null;
            }
            else if (_moveStep == 4 && t >= _stepAt + 3 && _holdAt == null)
            {
                _holdAt = party.Position;
            }
            else if (_moveStep == 4 && t >= _stepAt + 8)
            {
                _moveStep = 5;
                MoveChecks.Check("holds", party.Position.Distance(_holdAt.Value) < 0.1f, $"moved {party.Position.Distance(_holdAt.Value):F2} in 5 s");
                MoveChecks.Finish();
            }

            if (now >= _nextMoveLog && _moveStep > 0)
            {
                _nextMoveLog = now + 5;
                string town = _moveTown == null ? "" : $", {Math.Sqrt(_moveTown.GatePosition.DistanceSquared(party.Position)):F2} from {_moveTown.StringId}";
                string chase = _moveTarget == null ? "" : $", {Math.Sqrt(_moveTarget.Position.DistanceSquared(party.Position)):F2} from {_moveTarget.StringId}";
                ModLog.Info($"[Dev] Move t={t:F0}s: at {party.Position.X:F2},{party.Position.Y:F2}, behavior {party.DefaultBehavior}/{party.ShortTermBehavior}, " +
                            $"settlement {party.CurrentSettlement?.StringId ?? "-"}{town}{chase}");
            }
        }

        /// <summary>MBMP_PROTECT=1 (host): the AI leaves remote players alone, for scenarios about something else.</summary>
        private static readonly bool Protect = Environment.GetEnvironmentVariable("MBMP_PROTECT") == "1";

        private static void ProtectPlayers()
        {
            if (!Protect || CoopSession.Role != CoopRole.Host || TaleWorlds.CampaignSystem.Campaign.Current == null) return;
            foreach (var hero in CoopPlayersBehavior.Current?.RemotePlayerHeroes() ?? Enumerable.Empty<TaleWorlds.CampaignSystem.Hero>())
            {
                var party = RemoteCaptivity.PartyOf(hero);
                if (party != null && !party.ShouldBeIgnored) party.IgnoreForHours(48f);
            }
        }

        private static void TickInGame()
        {
            ForceHostTime();
            ProtectPlayers();
            TickClientMove();
            DevTradeScenario.Tick();
            DevArmyScenario.Tick();
            DevBehaviorScenario.Tick();
            DevSoakScenario.Tick();
            DevCaptiveScenario.Tick();
            DevHostileScenario.Tick();
            DevScreensScenario.Tick();
            DevTalksScenario.Tick();
            DevGarrisonScenario.Tick();
            DevClanScenario.Tick();
            if (_inGameActionsDone || TaleWorlds.CampaignSystem.Campaign.Current == null) return;
            try
            {
                if (SaveAsAfterJoin != null && CoopSession.Role == CoopRole.Host && CoopSession.PlayersInGame > 0)
                {
                    _inGameActionsDone = true;
                    ModLog.Info($"[Dev] Saving the session as '{SaveAsAfterJoin}'");
                    TaleWorlds.CampaignSystem.Campaign.Current.SaveHandler.SaveAs(SaveAsAfterJoin);
                }
                else if (TrySaveAsClient && CoopSession.IsClientInGame)
                {
                    _inGameActionsDone = true;
                    ModLog.Info("[Dev] Client tries to quick save");
                    TaleWorlds.CampaignSystem.Campaign.Current.SaveHandler.QuickSaveCurrentGame();
                }
            }
            catch (Exception ex)
            {
                _inGameActionsDone = true;
                ModLog.Error("[Dev] In-game automation failed", ex);
            }
        }

        private static TaleWorlds.SaveSystem.SaveGameFileInfo FindSave(string name)
        {
            var save = MBSaveLoad.GetSaveFiles().FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (save == null) ModLog.Error($"[Dev] Save '{name}' not found");
            return save;
        }
    }
}

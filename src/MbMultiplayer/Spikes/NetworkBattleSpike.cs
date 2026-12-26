using HarmonyLib;
using LiteNetLib.Utils;
using MbMultiplayer.Core.Battle;
using MbMultiplayer.Core.Transport;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using AgentState = MbMultiplayer.Core.Battle.AgentState;
using MathF = TaleWorlds.Library.MathF;

namespace MbMultiplayer.Spikes
{
    /// <summary>
    /// Spike S6: can we synchronize a field battle's agents ourselves (D5), and up to how many?
    ///
    /// MBMP_S6=100,250,500 on both copies of a co-op session. For each number the host opens a field
    /// battle scene, spawns that many soldiers on two sides and lets the game's AI fight; the client
    /// opens the same scene with the same soldiers under no control of their own and shows what the host
    /// sends: movement, attack animations, health, deaths. Nobody plays; both copies measure.
    /// MBMP_S6_SECONDS: length of each battle (60). MBMP_S6_RATE: state updates per second (20).
    /// MBMP_S6_LAG on the client: pretend the network is that many ms slow, with a jitter of 40% and 2% of state packets lost.
    /// MBMP_S6_STEER=0..4 on the client: how agents are led to their places, one value per battle (see Steering).
    /// </summary>
    internal static class NetworkBattleSpike
    {
        private static readonly int[] Sizes = (Environment.GetEnvironmentVariable("MBMP_S6") ?? "")
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        public static readonly float Seconds = float.TryParse(Environment.GetEnvironmentVariable("MBMP_S6_SECONDS"), out float s) ? s : 60f;
        public static readonly float Rate = float.TryParse(Environment.GetEnvironmentVariable("MBMP_S6_RATE"), out float r) ? r : 20f;

        private static readonly Steering[] Steers = (Environment.GetEnvironmentVariable("MBMP_S6_STEER") ?? "")
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(v => (Steering)int.Parse(v)).ToArray();

        public static Steering CurrentSteering => _clientBattles < Steers.Length ? Steers[_clientBattles] : Steering.VelocityBoth;

        public static bool Enabled => Sizes.Length > 0;

        private static int _next;
        private static float _wait = 10f;
        private static bool _attached, _reported;
        private static readonly Dev.DevChecks Checks = new Dev.DevChecks("Battle");

        /// <summary>The battle this copy is in, if any.</summary>
        public static NetworkBattleLogic Current;

        public static void Tick(float dt)
        {
            if (!Enabled || Campaign.Current == null) return;
            if (!_attached)
            {
                _attached = true;
                CoopSession.BattleMessage += OnMessage;
            }
            if (Mission.Current != null || !(GameStateManager.Current?.ActiveState is TaleWorlds.CampaignSystem.GameState.MapState)) return;
            if (CoopSession.Role == CoopRole.Client)
            {
                if (_begin != null)
                {
                    BattleBegin begin = _begin;
                    _begin = null;
                    if (_firstBattle == CampaignTime.Zero) _firstBattle = CampaignTime.Now;
                    Open(begin.Scene, begin.Agents, false, begin.Battle);
                }
                else if (_clientBattles == Sizes.Length && !_reported)
                {
                    _reported = true;
                    Checks.Check("the campaign went on during the host's battles", (CampaignTime.Now - _firstBattle).ToHours > Seconds * Sizes.Length * 0.2f,
                                 $"{(CampaignTime.Now - _firstBattle).ToHours:F1} hours");
                    Checks.Finish();
                }
                return;
            }
            if (CoopSession.PlayersInGame == 0 || _next >= Sizes.Length) return;
            _wait -= dt;
            if (_wait > 0) return;
            _wait = 10f;
            int agents = Sizes[_next++];
            string scene = GameSceneDataManager.Instance.SingleplayerBattleScenes
                .Where(d => !d.IsNaval && d.Terrain == TerrainType.Plain).OrderBy(d => d.SceneID, StringComparer.Ordinal).First().SceneID;
            CoopSession.SendBattle(new BattleBegin { Battle = (byte)_next, Scene = scene, Agents = agents }, Delivery.ReliableOrdered);
            Open(scene, agents, true, (byte)_next);
        }

        private static BattleBegin _begin;
        private static int _clientBattles;
        private static CampaignTime _firstBattle;
        /// <summary>Messages that arrive while the client is still loading the scene.</summary>
        private static readonly Queue<IBattleMessage> Early = new Queue<IBattleMessage>();

        private static void OnMessage(IBattleMessage message)
        {
            if (message is BattleBegin begin)
            {
                _begin = begin;
                Early.Clear();
            }
            else if (Current != null && Current.IsLoaded)
            {
                if (Lag <= 0f) Current.OnMessage(message);
                else if (!(message is BattleStates)) Delayed.Add(new KeyValuePair<double, IBattleMessage>(Clock.Elapsed.TotalMilliseconds + Lag * 1.4, message));
                else if (Network.NextDouble() >= 0.02) Delayed.Add(new KeyValuePair<double, IBattleMessage>(Clock.Elapsed.TotalMilliseconds + Lag * (1 + 0.4 * Network.NextDouble()), message));
            }
            else if (!(message is BattleStates)) Early.Enqueue(message);
        }

        private static readonly float Lag = float.TryParse(Environment.GetEnvironmentVariable("MBMP_S6_LAG"), out float lag) ? lag : 0f;
        private static readonly List<KeyValuePair<double, IBattleMessage>> Delayed = new List<KeyValuePair<double, IBattleMessage>>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly Random Network = new Random(1);

        /// <summary>Hands over what the pretended network has carried by now, in order of arrival.</summary>
        public static void DeliverDelayed()
        {
            if (Delayed.Count == 0) return;
            double now = Clock.Elapsed.TotalMilliseconds;
            List<KeyValuePair<double, IBattleMessage>> due = Delayed.Where(d => d.Key <= now).OrderBy(d => d.Key).ToList();
            Delayed.RemoveAll(d => d.Key <= now);
            foreach (KeyValuePair<double, IBattleMessage> d in due) Current.OnMessage(d.Value);
        }

        public static void DeliverEarly()
        {
            while (Early.Count > 0) Current.OnMessage(Early.Dequeue());
        }

        private static void Open(string scene, int agents, bool host, byte battle)
        {
            ModLog.Info($"[S6] Opening '{scene}' for {agents} agents as {(host ? "Battle Host" : "participant")}");
            var record = new MissionInitializerRecord(scene)
            {
                PlayingInCampaignMode = false,
                AtmosphereOnCampaign = AtmosphereInfo.GetInvalidAtmosphereInfo(),
                DecalAtlasGroup = 2,
            };
            MissionState.OpenNew("MbmpNetworkBattle", record, mission =>
            {
                var behaviors = new List<MissionBehavior> { new NetworkBattleLogic(agents, host, battle) };
                if (host) behaviors.Add(new AgentHumanAILogic());
                return behaviors.ToArray();
            });
        }

        public static void OnClientFinished(int agents, NetworkBattleLogic battle)
        {
            _clientBattles++;
            Checks.Check($"{agents}: same agents", battle.Spawned == agents, $"{battle.Spawned} of {agents}");
            Checks.Check($"{agents}: deaths match", battle.HostAlive == battle.AliveAtEnd, $"host {battle.HostAlive}, here {battle.AliveAtEnd}");
            // Apart: horses are less exact, and how many of them survive differs from battle to battle.
            Checks.Check($"{agents}: positions", battle.Samples > agents && battle.FootErrorP95 < 1f && battle.MountErrorP95 < 1.6f,
                         $"p95 on foot {battle.FootErrorP95:F2} m, mounts {battle.MountErrorP95:F2} m, all {battle.PositionErrorP95:F2} m of {battle.Samples} samples");
            Checks.Check($"{agents}: no errors", battle.Errors == 0, $"{battle.Errors}");
        }
    }

    internal enum Steering
    {
        /// <summary>The host's input bent towards the right place.</summary>
        Input,
        /// <summary>The same, bent three times as hard.</summary>
        StrongInput,
        /// <summary>Walk with the speed the host's agent has, plus what is needed to catch up.</summary>
        Velocity,
        /// <summary>The same, given to both the rider and the horse.</summary>
        VelocityBoth,
        /// <summary>The same, given to the horse instead of its rider.</summary>
        VelocityMount,
    }

    /// <summary>One battle, on either side.</summary>
    internal sealed class NetworkBattleLogic : MissionLogic, IAgentStateDecider
    {
        private readonly int _size;
        private readonly bool _host;
        private readonly byte _battle;
        private readonly Dictionary<ushort, Agent> _agents = new Dictionary<ushort, Agent>();
        private readonly Dictionary<Agent, ushort> _ids = new Dictionary<Agent, ushort>();
        private ushort _nextId = 1;
        private float _time, _fightTime, _untilSend, _nextReport = 10f, _endIn = -1f;
        private bool _fighting, _finished;
        private uint _tick;

        public bool IsLoaded { get; private set; }
        public int Spawned { get; private set; }
        public int HostAlive { get; private set; } = -1;
        public int AliveAtEnd { get; private set; } = -1;
        public int Samples => _errorsAll.Count;
        public int Errors { get; private set; }
        public float PositionErrorP95 => Percentile(_errorsAll, 0.95f);
        public float FootErrorP95 => Percentile(_errorsFoot, 0.95f);
        public float MountErrorP95 => Percentile(_errorsMounts, 0.95f);
        public int AliveHere => _agents.Values.Count(a => a.IsHuman && a.IsActive());
        public bool IsHost => _host;

        // Measurements: the running 10 s window and the whole battle.
        private readonly Stopwatch _frame = Stopwatch.StartNew();
        private readonly List<float> _frames = new List<float>(), _framesAll = new List<float>();
        private readonly List<float> _errors = new List<float>(), _errorsAll = new List<float>(), _errorsMounts = new List<float>(), _errorsFoot = new List<float>();
        private readonly Steering _steering = NetworkBattleSpike.CurrentSteering;
        private readonly Dictionary<ushort, KeyValuePair<uint, Vec2>> _previous = new Dictionary<ushort, KeyValuePair<uint, Vec2>>();
        private readonly Stopwatch _own = new Stopwatch();
        private long _bytes, _bytesAll, _packets, _states, _teleports, _lost, _late;
        private uint _lastTick;

        public override MissionBehaviorType BehaviorType => MissionBehaviorType.Other;

        public NetworkBattleLogic(int size, bool host, byte battle)
        {
            _battle = battle;
            _size = size;
            _host = host;
            NetworkBattleSpike.Current = this;
        }

        public override void OnBehaviorInitialize()
        {
            base.OnBehaviorInitialize();
            Mission.Teams.Add(BattleSideEnum.Defender, 0xFF3060C0, 0xFFFFFFFF);
            Mission.Teams.Add(BattleSideEnum.Attacker, 0xFFC03030, 0xFFFFFFFF);
            Mission.PlayerTeam = Mission.DefenderTeam;
        }

        public override void AfterStart()
        {
            base.AfterStart();
            Mission.SetMissionMode(MissionMode.Battle, true);
        }

        public override void OnMissionTick(float dt)
        {
            base.OnMissionTick(dt);
            float frame = (float)_frame.Elapsed.TotalMilliseconds;
            _frame.Restart();
            if (_finished) return;
            _time += dt;
            try
            {
                if (!IsLoaded && _time > 1f)
                {
                    IsLoaded = true;
                    if (_host) SpawnArmies();
                    else NetworkBattleSpike.DeliverEarly();
                }
                if (!_host) NetworkBattleSpike.DeliverDelayed();
                if (!_fighting) return;
                _fightTime += dt;
                if (_fightTime > 2f) // the first frames load models
                {
                    _frames.Add(frame);
                    _framesAll.Add(frame);
                }
                if (_host)
                {
                    _untilSend -= dt;
                    if (_untilSend <= 0f)
                    {
                        _untilSend = Math.Max(_untilSend + 1f / NetworkBattleSpike.Rate, 0f);
                        _own.Start();
                        try { SendStates(); }
                        finally { _own.Stop(); }
                    }
                    if (_fightTime >= NetworkBattleSpike.Seconds && _endIn < 0f)
                    {
                        CoopSession.SendBattle(new BattleEnd { Alive = AliveHere }, Delivery.ReliableOrdered);
                        _endIn = 3f;
                    }
                }
                if (_fightTime >= _nextReport)
                {
                    _nextReport += 10f;
                    Report($"t={_fightTime:F0}s", _frames, _errors, _bytes, 10f);
                    _frames.Clear();
                    _errors.Clear();
                    _bytes = 0;
                    _own.Reset();
                }
                if (_endIn >= 0f && (_endIn -= dt) < 0f) Finish();
            }
            catch (Exception ex)
            {
                Fail("tick", ex);
            }
        }

        private void Fail(string what, Exception ex)
        {
            if (Errors++ < 10) ModLog.Error($"[S6] {what} failed", ex);
        }

        // ---------------------------------------------------------------- Battle Host

        private void SpawnArmies()
        {
            Vec2 center = Center();
            var spawn = new BattleSpawn();
            var random = new Random(12345);
            foreach (Team team in new[] { Mission.DefenderTeam, Mission.AttackerTeam })
            {
                bool defender = team.Side == BattleSideEnum.Defender;
                string culture = defender ? "vlandia" : "empire";
                List<CharacterObject> troops = CharacterObject.All
                    .Where(c => !c.IsHero && c.Occupation == Occupation.Soldier && c.Culture?.StringId == culture && c.Tier >= 2 && c.Tier <= 4)
                    .OrderBy(c => c.StringId, StringComparer.Ordinal).ToList();
                float sign = defender ? -1f : 1f;
                Vec2 facing = new Vec2(0f, -sign);
                int count = _size / 2;
                int perRow = Math.Max(10, (int)Math.Sqrt(count * 4));
                for (int i = 0; i < count; i++)
                {
                    CharacterObject troop = troops[random.Next(troops.Count)];
                    Vec2 at = center + new Vec2((i % perRow - perRow / 2f) * 1.8f, sign * (35f + i / perRow * 3f));
                    float z = 0f;
                    Mission.Scene.GetHeightAtPoint(at, BodyFlags.CommonCollisionExcludeFlags, ref z);
                    int seed = random.Next();
                    Agent agent = Spawn(troop, team, at.ToVec3(z), facing, seed, AgentControllerType.AI);
                    var entry = new AgentSpawn
                    {
                        Id = Register(agent), Troop = troop.StringId, Side = (byte)team.Side, Seed = seed,
                        X = at.x, Y = at.y, Z = z, Yaw = facing.RotationInRadians,
                    };
                    if (agent.MountAgent != null) entry.MountId = Register(agent.MountAgent);
                    spawn.Agents.Add(entry);
                }
            }
            Spawned = spawn.Agents.Count;
            CoopSession.SendBattle(spawn, Delivery.ReliableOrdered);
            ModLog.Info($"[S6] Spawned {Spawned} soldiers and {_agents.Count - Spawned} mounts around {center}; waiting for the participant");
        }

        private Vec2 Center()
        {
            Vec2 sum = Vec2.Zero;
            int n = 0;
            foreach (KeyValuePair<string, ICollection<Vec2>> boundary in Mission.Boundaries)
            {
                foreach (Vec2 p in boundary.Value)
                {
                    sum += p;
                    n++;
                }
            }
            return n > 0 ? sum * (1f / n) : new Vec2(200f, 200f);
        }

        private ushort Register(Agent agent)
        {
            ushort id = _nextId++;
            _agents[id] = agent;
            _ids[agent] = id;
            return id;
        }

        private Agent Spawn(CharacterObject troop, Team team, Vec3 position, Vec2 facing, int seed, AgentControllerType controller)
        {
            AgentBuildData data = new AgentBuildData(troop).TroopOrigin(new BasicBattleAgentOrigin(troop)).Team(team)
                .Controller(controller).EquipmentSeed(seed).InitialPosition(in position).InitialDirection(in facing)
                .BodyProperties(BodyProperties.GetRandomBodyProperties(troop.Race, troop.IsFemale, troop.GetBodyPropertiesMin(),
                    troop.GetBodyPropertiesMax(), 0, seed, troop.BodyPropertyRange.HairTags, troop.BodyPropertyRange.BeardTags, troop.BodyPropertyRange.TattooTags, 0f))
                .ClothingColor1(team.Color).ClothingColor2(team.Color2);
            if (controller == AgentControllerType.AI) data = data.Formation(team.GetFormation(troop.GetFormationClass()));
            Agent agent = Mission.SpawnAgent(data);
            agent.WieldInitialWeapons();
            return agent;
        }

        private void StartFight()
        {
            _fighting = true;
            if (!_host) return;
            foreach (Team team in Mission.Teams)
            {
                foreach (Formation formation in team.FormationsIncludingEmpty)
                {
                    if (formation.CountOfUnits == 0) continue;
                    formation.SetControlledByAI(false);
                    formation.SetMovementOrder(MovementOrder.MovementOrderCharge);
                }
            }
            foreach (Agent agent in _agents.Values)
            {
                if (agent.IsAIControlled && agent.IsHuman) agent.SetWatchState(Agent.WatchState.Alarmed);
            }
        }

        private readonly NetDataWriter _writer = new NetDataWriter(true, 2048);

        private void SendStates()
        {
            _tick++;
            foreach (KeyValuePair<ushort, Agent> pair in _agents)
            {
                Agent agent = pair.Value;
                if (!agent.IsActive()) continue;
                Capture(pair.Key, agent).Write(_writer);
                _states++;
                if (_writer.Length > BattleStates.MaxPayload - 24) Flush();
            }
            Flush();
        }

        private void Flush()
        {
            if (_writer.Length == 0) return;
            int sent = CoopSession.SendBattle(new BattleStates { Battle = _battle, Tick = _tick, Payload = _writer.CopyData() }, Delivery.Unreliable);
            _bytes += sent;
            _bytesAll += sent;
            _packets++;
            _writer.Reset();
        }

        private const Agent.MovementControlFlag Combat = Agent.MovementControlFlag.AttackMask | Agent.MovementControlFlag.DefendMask;

        private static AgentState Capture(ushort id, Agent agent)
        {
            Vec3 position = agent.Position, look = agent.LookDirection;
            Vec2 input = agent.MovementInputVector;
            var state = new AgentState
            {
                Id = id, X = position.x, Y = position.y, Z = position.z,
                MoveYaw = agent.GetMovementDirection().RotationInRadians, LookYaw = look.AsVec2.RotationInRadians,
                LookPitch = (float)Math.Asin(MathF.Clamp(look.z, -1f, 1f)),
                InputX = input.x, InputY = input.y, Health = (byte)MathF.Clamp(agent.Health / agent.HealthLimit * 255f, 1f, 255f),
                Action0 = -1, Action1 = -1, Flags = (ushort)(agent.MovementFlags & Combat),
            };
            if (agent.IsHuman)
            {
                EquipmentIndex main = agent.GetPrimaryWieldedItemIndex();
                state.MainHand = (sbyte)main;
                state.OffHand = (sbyte)agent.GetOffhandWieldedItemIndex();
                if (main != EquipmentIndex.None) state.Usage = (byte)agent.Equipment[main].CurrentUsageIndex;
            }
            // Walking and running animations follow from the movement; only the special ones travel.
            if (IsSpecial(agent.GetCurrentActionType(0)))
            {
                state.Action0 = (short)agent.GetCurrentAction(0).Index;
                state.Progress0 = agent.GetCurrentActionProgress(0);
            }
            if (agent.IsHuman && agent.GetCurrentActionType(1) != Agent.ActionCodeType.Other)
            {
                state.Action1 = (short)agent.GetCurrentAction(1).Index;
                state.Progress1 = agent.GetCurrentActionProgress(1);
            }
            return state;
        }

        private static bool IsSpecial(Agent.ActionCodeType type) =>
            type >= Agent.ActionCodeType.Fall && type <= Agent.ActionCodeType.JumpEndHard ||
            type >= Agent.ActionCodeType.Kick && type <= Agent.ActionCodeType.WeaponBash ||
            type >= Agent.ActionCodeType.Rear && type <= Agent.ActionCodeType.MountStrike;

        public override void OnAgentRemoved(Agent affectedAgent, Agent affectorAgent, TaleWorlds.Core.AgentState agentState, KillingBlow blow)
        {
            base.OnAgentRemoved(affectedAgent, affectorAgent, agentState, blow);
            if (_host) OnHostRemoved(affectedAgent, agentState == TaleWorlds.Core.AgentState.Killed);
        }

        // ---------------------------------------------------------------- Participant

        public void OnMessage(IBattleMessage message)
        {
            _own.Start();
            try
            {
                switch (message)
                {
                    case BattleReady ready when _host:
                        ModLog.Info($"[S6] The participant has {ready.Agents} agents; fight");
                        StartFight();
                        break;
                    case BattleSpawn spawn when !_host:
                        foreach (AgentSpawn a in spawn.Agents) SpawnRemote(a);
                        CoopSession.SendBattle(new BattleReady { Agents = _agents.Count }, Delivery.ReliableOrdered);
                        StartFight();
                        break;
                    case BattleStates states when !_host:
                        OnStates(states);
                        break;
                    case BattleAgentRemoved removed when !_host:
                        if (_agents.TryGetValue(removed.Id, out Agent dead) && dead.IsActive())
                        {
                            Kill(dead, removed.Killed);
                        }
                        break;
                    case BattleEnd end when !_host:
                        HostAlive = end.Alive;
                        AliveAtEnd = AliveHere;
                        _endIn = 1f;
                        break;
                }
            }
            catch (Exception ex)
            {
                Fail(message.GetType().Name, ex);
            }
            _own.Stop();
        }

        private TaleWorlds.Core.AgentState _fate = TaleWorlds.Core.AgentState.None;

        /// <summary>
        /// Kills an agent the way the host's engine does. Not Agent.MakeDead: that is for the game's own network
        /// clients, it leaves a rider on a dead horse, and the engine crashes at its next tick of the rider.
        /// </summary>
        private void Kill(Agent agent, bool killed)
        {
            var blow = new Blow(agent.Index)
            {
                DamageType = DamageTypes.Blunt, BoneIndex = agent.Monster.HeadLookDirectionBoneIndex, GlobalPosition = agent.Position,
                BaseMagnitude = 1000f, InflictedDamage = 1000, SwingDirection = agent.LookDirection, Direction = agent.LookDirection, DamageCalculated = true,
            };
            blow.WeaponRecord.FillAsMeleeBlow(null, null, -1, -1);
            _fate = killed ? TaleWorlds.Core.AgentState.Killed : TaleWorlds.Core.AgentState.Unconscious;
            try { agent.Die(blow); }
            finally { _fate = TaleWorlds.Core.AgentState.None; }
        }

        /// <summary>Killed or wounded is the host's decision too.</summary>
        public TaleWorlds.Core.AgentState GetAgentState(Agent effectedAgent, float deathProbability, out bool usedSurgery)
        {
            usedSurgery = false;
            return _fate;
        }

        private void SpawnRemote(AgentSpawn a)
        {
            var troop = TaleWorlds.ObjectSystem.MBObjectManager.Instance.GetObject<CharacterObject>(a.Troop);
            Team team = a.Side == (byte)BattleSideEnum.Defender ? Mission.DefenderTeam : Mission.AttackerTeam;
            Agent agent = Spawn(troop, team, new Vec3(a.X, a.Y, a.Z), Vec2.FromRotation(a.Yaw), a.Seed, AgentControllerType.None);
            _agents[a.Id] = agent;
            _ids[agent] = a.Id;
            if (a.MountId != 0 && agent.MountAgent != null)
            {
                _agents[a.MountId] = agent.MountAgent;
                _ids[agent.MountAgent] = a.MountId;
            }
            Spawned++;
        }

        private void OnStates(BattleStates states)
        {
            if (states.Battle != _battle) return;
            _bytes += states.Payload.Length;
            _bytesAll += states.Payload.Length;
            _packets++;
            if (states.Tick < _lastTick)
            {
                _late++;
                return;
            }
            if (states.Tick > _lastTick + 1 && _lastTick != 0) _lost += states.Tick - _lastTick - 1;
            _lastTick = states.Tick;
            foreach (AgentState state in states.States())
            {
                _states++;
                if (_agents.TryGetValue(state.Id, out Agent agent) && agent.IsActive()) Apply(agent, state);
            }
        }

        /// <summary>Beyond this an agent is put where it belongs at once; below it walks there.</summary>
        private const float TeleportDistance = 1.5f;

        /// <summary>Part of the distance to the right place covered in a second, on top of the host's speed.</summary>
        private const float CatchUpRate = 4f;

        private Vec2 HostVelocity(AgentState s, Vec2 position)
        {
            Vec2 velocity = Vec2.Zero;
            if (_previous.TryGetValue(s.Id, out KeyValuePair<uint, Vec2> before) && _lastTick > before.Key)
            {
                velocity = (position - before.Value) * (NetworkBattleSpike.Rate / (_lastTick - before.Key));
            }
            _hostVelocity[s.Id] = velocity;
            _previous[s.Id] = new KeyValuePair<uint, Vec2>(_lastTick, position);
            return velocity;
        }

        // Speeds of agents that move on the host: there, here.
        private readonly double[] _speeds = new double[4];
        private readonly Dictionary<ushort, Vec2> _hostVelocity = new Dictionary<ushort, Vec2>();
        private long _teleportsMounts;

        private void Measure(Agent agent, AgentState s)
        {
            if (!_hostVelocity.TryGetValue(s.Id, out Vec2 v) || v.Length < 1f) return;
            int i = agent.IsMount ? 2 : 0;
            _speeds[i] += v.Length;
            _speeds[i + 1] += agent.GetRealGlobalVelocity().AsVec2.Length;
        }

        private void Apply(Agent agent, AgentState s)
        {
            // Between a death and the fall a horse and its rider still point at each other, but the engine has
            // already dropped the dead one's movement: steering or teleporting the pair then crashes.
            Agent partner = agent.IsMount ? agent.RiderAgent : agent.MountAgent;
            if (partner != null && !partner.IsActive()) return;
            bool rider = agent.IsHuman && agent.HasMount;
            var position = new Vec3(s.X, s.Y, s.Z);
            if (!rider)
            {
                Vec2 off = position.AsVec2 - agent.Position.AsVec2;
                float error = off.Length;
                if (_fightTime > 2f)
                {
                    _errors.Add(error);
                    _errorsAll.Add(error);
                    (agent.IsMount ? _errorsMounts : _errorsFoot).Add(error);
                }
                if (error > TeleportDistance)
                {
                    agent.TeleportToPosition(position);
                    _teleports++;
                    if (agent.IsMount) _teleportsMounts++;
                    off = Vec2.Zero;
                }
                Vec2 facing = Vec2.FromRotation(s.MoveYaw);
                // A horse goes where its rider's input says; its own is ignored.
                Agent driver = agent.IsMount && agent.RiderAgent != null && _steering != Steering.VelocityMount ? agent.RiderAgent : agent;
                driver.SetMovementDirection(in facing);
                if (_steering >= Steering.Velocity)
                {
                    Vec2 velocity = HostVelocity(s, position.AsVec2) + off * CatchUpRate;
                    float speed = velocity.Length;
                    Measure(agent, s);
                    if (speed < 0.15f)
                    {
                        driver.MovementInputVector = Vec2.Zero;
                    }
                    else
                    {
                        driver.SetMaximumSpeedLimit(speed, false);
                        if (agent.IsMount && speed > 1.5f) // a horse cannot walk sideways: turn it to where it must go
                        {
                            facing = velocity * (1f / speed);
                            driver.SetMovementDirection(in facing);
                        }
                        driver.MovementInputVector = facing.TransformToLocalUnitF(velocity * (1f / speed));
                    }
                }
                if (_steering == Steering.VelocityBoth && driver != agent)
                {
                    agent.SetMovementDirection(in facing);
                    agent.SetMaximumSpeedLimit(driver.GetMaximumSpeedLimit(), false);
                    agent.MovementInputVector = driver.MovementInputVector;
                }
                if (_steering < Steering.Velocity)
                {
                    Vec2 input = new Vec2(s.InputX, s.InputY);
                    float gain = _steering == Steering.StrongInput ? 3f : 1f;
                    if (error > 0.1f && error <= TeleportDistance) input += facing.TransformToLocalUnitF(off * gain);
                    float length = input.Length;
                    driver.MovementInputVector = length > 1f ? input * (1f / length) : input;
                }
            }
            float cos = MathF.Cos(s.LookPitch);
            Vec2 look = Vec2.FromRotation(s.LookYaw);
            agent.LookDirection = new Vec3(look.x * cos, look.y * cos, MathF.Sin(s.LookPitch));
            agent.Health = Math.Max(1f, s.Health / 255f * agent.HealthLimit);
            ApplyAction(agent, 0, s.Action0, s.Progress0);
            if (agent.IsHuman)
            {
                // Attack animations belong to the weapon in hand.
                if (Wield(agent, s)) ApplyAction(agent, 1, s.Action1, s.Progress1);
                // Attacks are shown by their animation only; a guard also has to be held up.
                agent.MovementFlags = (Agent.MovementControlFlag)s.Flags & Agent.MovementControlFlag.DefendMask;
            }
        }

        /// <summary>Puts the host's weapons in the agent's hands; false if the agent does not have them.</summary>
        private static bool Wield(Agent agent, AgentState s)
        {
            var main = (EquipmentIndex)s.MainHand;
            var off = (EquipmentIndex)s.OffHand;
            if (main != EquipmentIndex.None && agent.Equipment[main].IsEmpty || off != EquipmentIndex.None && agent.Equipment[off].IsEmpty) return false;
            bool changed = false;
            if (agent.GetPrimaryWieldedItemIndex() != main || main != EquipmentIndex.None && agent.Equipment[main].CurrentUsageIndex != s.Usage)
            {
                agent.SetWieldedItemIndexAsClient(Agent.HandIndex.MainHand, main, true, false, s.Usage);
                changed = true;
            }
            if (agent.GetOffhandWieldedItemIndex() != off)
            {
                agent.SetWieldedItemIndexAsClient(Agent.HandIndex.OffHand, off, true, false, s.Usage);
                changed = true;
            }
            if (changed) agent.UpdateAgentStats();
            return true;
        }

        // The game makes these only by name; both copies run the same version, so the index travels.
        private static readonly System.Reflection.ConstructorInfo NewAction = typeof(ActionIndexCache).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
        private static readonly Dictionary<short, ActionIndexCache> Actions = new Dictionary<short, ActionIndexCache>();

        private static ActionIndexCache Action(short index)
        {
            if (!Actions.TryGetValue(index, out ActionIndexCache action))
            {
                Actions[index] = action = (ActionIndexCache)NewAction.Invoke(new object[] { (int)index });
            }
            return action;
        }

        private static void ApplyAction(Agent agent, int channel, short action, float progress)
        {
            if (action < 0) return;
            if (agent.GetCurrentAction(channel).Index != action)
            {
                agent.SetActionChannel(channel, Action(action), ignorePriority: true, startProgress: progress);
            }
            else if (Math.Abs(agent.GetCurrentActionProgress(channel) - progress) > 0.15f)
            {
                agent.SetCurrentActionProgress(channel, progress);
            }
        }

        // ---------------------------------------------------------------- Results

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            Report("TOTAL", _framesAll, _errorsAll, _bytesAll, Math.Max(1f, _fightTime));
            if (!_host) NetworkBattleSpike.OnClientFinished(_size, this);
            Mission.EndMission();
        }

        public override void OnRemoveBehavior()
        {
            if (NetworkBattleSpike.Current == this) NetworkBattleSpike.Current = null;
            base.OnRemoveBehavior();
        }

        private static float Percentile(List<float> values, float p)
        {
            if (values.Count == 0) return 0f;
            var sorted = new List<float>(values);
            sorted.Sort();
            return sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * p))];
        }

        private void Report(string label, List<float> frames, List<float> errors, long bytes, float seconds)
        {
            string text = $"[S6] {(_host ? "host" : "client")} {_size} {label}: alive {AliveHere}, frame avg {(frames.Count > 0 ? frames.Average() : 0f):F1} ms, " +
                          $"p95 {Percentile(frames, 0.95f):F1}, p99 {Percentile(frames, 0.99f):F1}; battle traffic {bytes / 1024f / seconds:F1} KB/s, " +
                          $"{_packets} packets, {_states} states; own work {_own.Elapsed.TotalMilliseconds:F0} ms";
            if (!_host)
            {
                text += $"; position error avg {(errors.Count > 0 ? errors.Average() : 0f):F2} m, p95 {Percentile(errors, 0.95f):F2}, max {Percentile(errors, 1f):F2}, foot p95 {Percentile(_errorsFoot, 0.95f):F2}, mounts p95 {Percentile(_errorsMounts, 0.95f):F2}, steering {_steering}, speed here/host foot {_speeds[1] / Math.Max(1, _speeds[0]):F2} mounts {_speeds[3] / Math.Max(1, _speeds[2]):F2}, " +
                        $"teleports {_teleports} (mounts {_teleportsMounts}), lost ticks {_lost}, late {_late}; campaign: {CoopSession.ClientStateStats}";
            }
            ModLog.Info(text);
        }

        /// <summary>The host tells of every death; its own agents die by the game's rules.</summary>
        public void OnHostRemoved(Agent agent, bool killed)
        {
            if (_ids.TryGetValue(agent, out ushort id))
            {
                CoopSession.SendBattle(new BattleAgentRemoved { Id = id, Killed = killed }, Delivery.ReliableOrdered);
            }
        }
    }

    /// <summary>A participant's soldiers are hurt only by the host's word.</summary>
    [HarmonyPatch(typeof(Agent), nameof(Agent.RegisterBlow))]
    internal static class NetworkBattleBlowPatch
    {
        private static bool Prefix() => NetworkBattleSpike.Current == null || NetworkBattleSpike.Current.IsHost;
    }
}

using HarmonyLib;
using MbMultiplayer.Diagnostics;
using MbMultiplayer.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Host side (M2.1a, D12): campaign AI that decides for a clan, hero or party and spares only
    /// the single player (Clan.PlayerClan, Hero.MainHero, MobileParty.MainParty). Each guarded method
    /// gets the treatment the game gives its own player, for remote players too:
    ///   Skip       — the method only returns early for the player: skip it (a bool method answers false);
    ///   AsPlayer   — the player check sits inside shared logic: run it with PlayerContext switched to
    ///                the remote player (e.g. clan finances: no AI subsidy or free income, and the
    ///                player's own alleys and workshops through Hero.MainHero);
    ///   Local      — code reached from inside an AsPlayer call that must run for the local player
    ///                (it updates the local map screen); the switch is suspended for its duration.
    /// The rows come from docs/M2.1-inventory.md (sections 1 and 3–6, high priority). Only a remote
    /// player's own hero, clan, party and army are affected: AI clans in a player's kingdom and AI
    /// kingdoms keep their AI. The context is switched only on the main thread.
    ///
    /// Patching some small DefaultClanFinanceModel helpers (CalculateClanExpensesInternal,
    /// AddPlayerClanIncomeFromOwnedAlleys) crashes the game natively while loading a save (bisected
    /// 2026-10-16); the public entry points are patched instead.
    /// </summary>
    internal static class SinglePlayerGuards
    {
        private enum Mode
        {
            Skip,
            AsPlayer,
            Local,
        }

        /// <summary>Who the call belongs to, from the instance and the method's first two arguments.</summary>
        private sealed class Owner
        {
            public Func<object, object, object, Hero> Find;
            public bool UsesSecond;
        }

        private sealed class Guard
        {
            public string Name;
            public Mode Mode;
            public Owner Owner;
            public long Hits;
            public long OffMainThread;
        }

        private static readonly Dictionary<string, Guard> Guards = new Dictionary<string, Guard>();
        private static readonly Dictionary<string, MethodInfo> Targets = new Dictionary<string, MethodInfo>();

        private static string Key(MethodBase method) => method.DeclaringType?.FullName + "." + method.Name;

        private const string Behaviors = "TaleWorlds.CampaignSystem.CampaignBehaviors.";
        private const string Models = "TaleWorlds.CampaignSystem.GameComponents.";
        private const string Core = "TaleWorlds.CampaignSystem.";

        /// <summary>Finds the methods to guard, without patching them.</summary>
        public static void Register()
        {
            if (Guards.Count > 0) return;
            // 1. Armies (M2.1b): an army led by a remote player follows the player's rules — no AI
            // gathering, cohesion boosts or dispersal, the player's cohesion loss and influence costs,
            // no influence charged per party joining (the player paid in the army screen).
            Add(Core + "Army", "HourlyTick", Mode.AsPlayer, ArmyLedByPlayer());
            Add(Core + "Army", "Gather", Mode.AsPlayer, ArmyLedByPlayer());
            Add(Core + "Army", "OnAddPartyInternal", Mode.AsPlayer, Either(ArmyLedByPlayer(), PartyLedByPlayer(0)));
            Add(Core + "Army", "DisperseInternal", Mode.Local, null); // refreshes "the player's" map screen
            Add(Models + "DefaultArmyManagementCalculationModel", "CalculateDailyCohesionChange", Mode.AsPlayer, ArmyOfPlayer(0));
            Add(Models + "DefaultArmyManagementCalculationModel", "CalculateTotalInfluenceCost", Mode.AsPlayer, ArmyOfPlayer(0));
            Add(Models + "DefaultArmyManagementCalculationModel", "CalculatePartyInfluenceCost", Mode.AsPlayer, PartyLedByPlayer(0));

            // 3. Troops and prisoners: AI recruiting, upgrading, prisoner recruiting and selling.
            Add(Behaviors + "RecruitmentCampaignBehavior", "HourlyTickParty", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "RecruitmentCampaignBehavior", "OnBeforeSettlementEntered", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "PartyUpgraderCampaignBehavior", "UpgradeReadyTroops", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "RecruitPrisonersCampaignBehavior", "DailyTickAIMobileParty", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "PartiesSellPrisonerCampaignBehavior", "OnSettlementEntered", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "PartiesSellPrisonerCampaignBehavior", "DailyTickSettlement", Mode.AsPlayer, FiefOfPlayer(0));
            Add(Behaviors + "GarrisonTroopsCampaignBehavior", "OnSettlementEntered", Mode.Skip, Either(PartyLedByPlayer(0), FiefOfPlayer(1)));

            // 4. Gold and goods: food, horses, loot, inventory, clan finances, fiefs.
            Add(Behaviors + "PartiesBuyFoodCampaignBehavior", "BuyFoodInternal", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "PartiesBuyHorseCampaignBehavior", "OnSettlementEntered", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "PartiesSellLootCampaignBehavior", "OnSettlementEntered", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "DiscardItemsCampaignBehavior", "HandlePartyInventory", Mode.Skip, PartyLedByPlayer(0));
            Add(Behaviors + "CaravansCampaignBehavior", "OnSettlementLeft", Mode.Skip, PartyLedByPlayer(0)); // sells "overweight" goods
            Add(Behaviors + "ClanVariablesCampaignBehavior", "MakeClanFinancialEvaluation", Mode.Skip, ClanOfPlayer(0));
            Add(Behaviors + "ClanVariablesCampaignBehavior", "UpdateClanSettlementsPaymentLimit", Mode.Skip, ClanOfPlayer(0));
            Add(Behaviors + "ClanVariablesCampaignBehavior", "UpdateClanSettlementAutoRecruitment", Mode.Skip, ClanOfPlayer(0));
            Add(Models + "DefaultClanFinanceModel", "CalculateClanGoldChange", Mode.AsPlayer, ClanOfPlayer(0));
            Add(Models + "DefaultClanFinanceModel", "CalculateClanIncome", Mode.AsPlayer, ClanOfPlayer(0));
            Add(Models + "DefaultClanFinanceModel", "CalculateClanExpenses", Mode.AsPlayer, ClanOfPlayer(0));
            Add(Behaviors + "BuildingsCampaignBehavior", "DailyTickSettlement", Mode.AsPlayer, FiefOfPlayer(0));

            // 5. Clan heroes: governors, new parties, relocation, party leaders, development.
            Add(Behaviors + "ClanVariablesCampaignBehavior", "UpdateGovernorsOfClan", Mode.Skip, ClanOfPlayer(0));
            Add(Models + "DefaultClanPoliticsModel", "CanHeroBeGovernor", Mode.Skip, PlayerHero(0));
            Add(Behaviors + "HeroSpawnCampaignBehavior", "ConsiderSpawningLordParties", Mode.Skip, ClanOfPlayer(0));
            Add(Behaviors + "HeroSpawnCampaignBehavior", "CanHeroMoveToAnotherSettlement", Mode.Skip, Either(PlayerHero(0), HeroOfPlayerClan(0)));
            Add(Behaviors + "TeleportationCampaignBehavior", "DailyTickParty", Mode.Skip, PartyOfPlayerClan(0));
            Add(Behaviors + "DisbandPartyCampaignBehavior", "OnPartyDisbandStarted", Mode.AsPlayer, PartyOfPlayerClan(0));
            Add(Behaviors + "CharacterDevelopmentCampaignBehavior", "ShouldDevelopCharacterStats", Mode.AsPlayer, Either(PlayerHero(0), HeroOfPlayerClan(0))); // clan members: the game option decides

            // 1.5: daily free skill XP for every hero but the player; parties chasing a player call it
            // off when the player's clan changes sides.
            Add(Behaviors + "HeroDailyXpCampaignBehavior", "IsEligibleForDailyXp", Mode.Skip, PlayerHero(0));
            Add(Behaviors + "AiBehaviors.AiPartyThinkBehavior", "OnClanChangedKingdom", Mode.AsPlayer, ClanOfPlayer(0));

            // Party roles: a clan member who dies, is captured or gets another duty loses theirs; a new party's leader gets some.
            Add(Behaviors + "PartyRolesCampaignBehavior", "OnHeroKilled", Mode.AsPlayer, HeroOfPlayerClan(0));
            Add(Behaviors + "PartyRolesCampaignBehavior", "OnHeroPrisonerTaken", Mode.AsPlayer, HeroOfPlayerClan(1));
            Add(Behaviors + "PartyRolesCampaignBehavior", "OnHeroGetsBusy", Mode.AsPlayer, HeroOfPlayerClan(0));
            Add(Behaviors + "PartyRolesCampaignBehavior", "OnPartySpawned", Mode.AsPlayer, PartyOfPlayerClan(0));
            Add(Behaviors + "TeleportationCampaignBehavior", "OnHeroComesOfAge", Mode.Skip, HeroOfPlayerClan(0));

            // 6. Marriage: the AI does not marry off a player's clan members.
            Add(Behaviors + "RomanceCampaignBehavior", "IsClanSuitableForNpcMarriage", Mode.Skip, ClanOfPlayer(0));

            // Death (R8): until a remote player can choose an heir (M3), their hero does not die of old age,
            // in labor or of battle wounds. The game would hand the clan to the AI. Every such death asks this method.
            Add(Core + "Hero", "CanDie", Mode.Skip, ThisPlayerHero());

            // Children: a player's child joins the player's clan and culture, whichever parent the player is.
            Add(Core + "HeroCreator", "DeliverOffSpring", Mode.AsPlayer, Either(PlayerHero(0), PlayerHero(1)));
            Add(Models + "DefaultPregnancyModel", "GetDailyChanceOfPregnancyForHero", Mode.AsPlayer, Either(PlayerHero(0), Arg(0, SpouseOfPlayer)));
        }

        public static void Apply(Harmony harmony)
        {
            Register();
            int patched = 0;
            // Diagnostics: MBMP_GUARDS_MAX=n patches only the first n guards (bisecting a faulty one).
            int max = int.TryParse(Environment.GetEnvironmentVariable("MBMP_GUARDS_MAX"), out int n) ? n : int.MaxValue;
            foreach (KeyValuePair<string, Guard> pair in Guards.ToList())
            {
                if (patched >= max)
                {
                    Guards.Remove(pair.Key);
                    continue;
                }
                try
                {
                    Guard guard = pair.Value;
                    MethodInfo target = Targets[pair.Key];
                    // Arguments are taken by position (__0, __1), not as __args.
                    string prefix = target.ReturnType == typeof(bool) && guard.Mode == Mode.Skip ? nameof(PrefixBool)
                        : guard.Owner != null && guard.Owner.UsesSecond ? nameof(PrefixTwoArgs)
                        : nameof(PrefixOneArg);
                    harmony.Patch(target,
                                  prefix: new HarmonyMethod(AccessTools.Method(typeof(SinglePlayerGuards), prefix)),
                                  finalizer: guard.Mode != Mode.Skip ? new HarmonyMethod(AccessTools.Method(typeof(SinglePlayerGuards), nameof(Finalizer))) : null);
                    patched++;
                }
                catch (Exception ex)
                {
                    GameApi.Record("guard", pair.Value.Name, false);
                    ModLog.Error($"[Guards] Could not patch {pair.Value.Name}", ex);
                    Guards.Remove(pair.Key);
                }
            }
            ModLog.Info($"[Guards] {patched} single-player guards extended to remote players");
        }

        private static void Add(string typeName, string method, Mode mode, Owner owner)
        {
            Type type = GameApi.Type(typeName);
            MethodInfo target = GameApi.Method(type, method);
            if (target == null) return;
            Targets[Key(target)] = target;
            Guards[Key(target)] = new Guard { Name = type.Name + "." + method, Mode = mode, Owner = owner };
        }

        private static Guard Find(MethodBase original) =>
            CoopSession.Role == CoopRole.Host && Guards.TryGetValue(Key(original), out Guard guard) ? guard : null;

        /// <summary>Returns false to skip the original.</summary>
        private static bool Run(Guard guard, object instance, object first, object second, out PlayerContext.Scope state)
        {
            state = null;
            if (guard == null) return true;
            if (guard.Mode == Mode.Local)
            {
                if (!PlayerContext.IsSwitched || !PlayerContext.OnMainThread) return true;
                guard.Hits++;
                state = PlayerContext.Suspend();
                return true;
            }
            Hero player = guard.Owner.Find(instance, first, second);
            if (player == null) return true;
            if (guard.Mode == Mode.Skip)
            {
                guard.Hits++;
                return false;
            }
            if (!PlayerContext.OnMainThread)
            {
                guard.OffMainThread++;
                return true;
            }
            guard.Hits++;
            state = PlayerContext.Enter(player);
            return true;
        }

        private static bool PrefixOneArg(MethodBase __originalMethod, object __instance, object __0, out PlayerContext.Scope __state) =>
            Run(Find(__originalMethod), __instance, __0, null, out __state);

        private static bool PrefixTwoArgs(MethodBase __originalMethod, object __instance, object __0, object __1, out PlayerContext.Scope __state) =>
            Run(Find(__originalMethod), __instance, __0, __1, out __state);

        private static bool PrefixBool(MethodBase __originalMethod, object __instance, object __0, ref bool __result)
        {
            Guard guard = Find(__originalMethod);
            if (guard?.Owner.Find(__instance, __0, null) == null) return true;
            guard.Hits++;
            __result = false; // what the game answers for its own player
            return false;
        }

        private static void Finalizer(PlayerContext.Scope __state) => PlayerContext.Exit(__state);

        /// <summary>Diagnostics: how often each guard acted, e.g. "UpgradeReadyTroops=12".</summary>
        public static string Describe() =>
            string.Join(", ", Guards.Values.Where(g => g.Hits > 0 || g.OffMainThread > 0)
                .Select(g => $"{g.Name}={g.Hits}" + (g.OffMainThread > 0 ? $" (+{g.OffMainThread} off the main thread, as AI)" : "")));

        // ------------------------------------------------------------ whose is it?

        private static Owner Arg(int i, Func<object, Hero> find) =>
            new Owner { Find = (self, a, b) => find(i == 0 ? a : b), UsesSecond = i > 0 };

        /// <summary>An Army instance method: the army's leader party belongs to a remote player.</summary>
        private static Owner ArmyLedByPlayer() =>
            new Owner { Find = (self, a, b) => LeaderOf(self as Army) };

        private static Owner ArmyOfPlayer(int i) => Arg(i, o => LeaderOf(o as Army));

        private static Hero LeaderOf(Army army)
        {
            MobileParty leader = army?.LeaderParty;
            return RemotePlayers.IsRemoteParty(leader) ? leader.LeaderHero : null;
        }

        private static Owner PartyLedByPlayer(int i) => Arg(i, o =>
        {
            MobileParty party = o as MobileParty ?? (o as PartyBase)?.MobileParty;
            return RemotePlayers.IsRemoteParty(party) ? party.LeaderHero : null;
        });

        private static Owner PartyOfPlayerClan(int i) => Arg(i, o => RemotePlayers.PlayerOfClan((o as MobileParty)?.ActualClan));

        private static Owner ClanOfPlayer(int i) => Arg(i, o => RemotePlayers.PlayerOfClan(o as Clan));

        private static Owner PlayerHero(int i) => Arg(i, o => RemotePlayers.IsRemoteHero(o as Hero) ? (Hero)o : null);

        private static Hero SpouseOfPlayer(object o)
        {
            Hero spouse = (o as Hero)?.Spouse;
            return RemotePlayers.IsRemoteHero(spouse) ? spouse : null;
        }

        /// <summary>A Hero instance method: the hero is a remote player's.</summary>
        private static Owner ThisPlayerHero() =>
            new Owner { Find = (self, a, b) => RemotePlayers.IsRemoteHero(self as Hero) ? (Hero)self : null };

        private static Owner HeroOfPlayerClan(int i) => Arg(i, o => RemotePlayers.PlayerOfClan((o as Hero)?.Clan));

        private static Owner FiefOfPlayer(int i) => Arg(i, o => RemotePlayers.PlayerOfClan((o as Settlement)?.OwnerClan));

        private static Owner Either(Owner a, Owner b) =>
            new Owner { Find = (self, x, y) => a.Find(self, x, y) ?? b.Find(self, x, y), UsesSecond = a.UsesSecond || b.UsesSecond };
    }
}

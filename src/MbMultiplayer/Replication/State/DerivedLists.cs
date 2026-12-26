using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Party.PartyComponents;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Library;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Lists the game keeps beside the saved state and never saves: who is in a settlement, a clan's and
    /// a kingdom's heroes, fiefs and war parties, parties by kind. The game updates them in property
    /// setters and builds them when loading; a client gets the saved fields directly and runs neither.
    /// After every state batch they are computed again from the saved fields, by the loader's rules.
    /// The lists are changed in place: screens hold references to them.
    /// The host's lists are the game's own work, so <see cref="Differences"/> there tests these rules.
    /// </summary>
    [UsesGameApi]
    internal static class DerivedLists
    {
        private static readonly FieldInfo SettlementParties = GameApi.Field(typeof(Settlement), "_partiesCache");
        private static readonly FieldInfo SettlementHeroes = GameApi.Field(typeof(Settlement), "_heroesWithoutPartyCache");
        private static readonly FieldInfo SettlementNotables = GameApi.Field(typeof(Settlement), "_notablesCache");

        private static readonly FieldInfo ClanSupporters = GameApi.Field(typeof(Clan), "_supporterNotablesCache");
        private static readonly FieldInfo ClanFiefs = GameApi.Field(typeof(Clan), "_fiefsCache");
        private static readonly FieldInfo ClanVillages = GameApi.Field(typeof(Clan), "_villagesCache");
        private static readonly FieldInfo ClanSettlements = GameApi.Field(typeof(Clan), "_settlementsCache");
        private static readonly FieldInfo ClanAliveLords = GameApi.Field(typeof(Clan), "_aliveLordsCache");
        private static readonly FieldInfo ClanDeadLords = GameApi.Field(typeof(Clan), "_deadLordsCache");
        private static readonly FieldInfo ClanHeroes = GameApi.Field(typeof(Clan), "_heroesCache");
        private static readonly FieldInfo ClanCompanions = GameApi.Field(typeof(Clan), "_companionsCache");
        private static readonly FieldInfo ClanWarParties = GameApi.Field(typeof(Clan), "_warPartyComponentsCache");
        private static readonly FieldInfo ClanDistanceDirty = GameApi.Field(typeof(Clan), "_distanceToClosestNonAllyFortificationCacheDirty");

        private static readonly FieldInfo KingdomClans = GameApi.Field(typeof(Kingdom), "_clans");
        private static readonly FieldInfo KingdomFiefs = GameApi.Field(typeof(Kingdom), "_fiefsCache");
        private static readonly FieldInfo KingdomTowns = GameApi.Field(typeof(Kingdom), "_townsCache");
        private static readonly FieldInfo KingdomVillages = GameApi.Field(typeof(Kingdom), "_villagesCache");
        private static readonly FieldInfo KingdomSettlements = GameApi.Field(typeof(Kingdom), "_settlementsCache");
        private static readonly FieldInfo KingdomHeroes = GameApi.Field(typeof(Kingdom), "_heroesCache");
        private static readonly FieldInfo KingdomAliveLords = GameApi.Field(typeof(Kingdom), "_aliveLordsCache");
        private static readonly FieldInfo KingdomDeadLords = GameApi.Field(typeof(Kingdom), "_deadLordsCache");
        private static readonly FieldInfo KingdomWarParties = GameApi.Field(typeof(Kingdom), "_warPartyComponentsCache");
        private static readonly FieldInfo KingdomDistanceDirty = GameApi.Field(typeof(Kingdom), "_distanceToClosestNonAllyFortificationCacheDirty");

        private static readonly FieldInfo Factions = GameApi.Field(typeof(CampaignObjectManager), "_factions");
        private static readonly FieldInfo Bandits = GameApi.Field(typeof(CampaignObjectManager), "_banditParties");
        private static readonly FieldInfo Caravans = GameApi.Field(typeof(CampaignObjectManager), "_caravanParties");
        private static readonly FieldInfo Patrols = GameApi.Field(typeof(CampaignObjectManager), "_patrolParties");
        private static readonly FieldInfo Lords = GameApi.Field(typeof(CampaignObjectManager), "_lordParties");
        private static readonly FieldInfo Militias = GameApi.Field(typeof(CampaignObjectManager), "_militiaParties");
        private static readonly FieldInfo Villagers = GameApi.Field(typeof(CampaignObjectManager), "_villagerParties");
        private static readonly FieldInfo Customs = GameApi.Field(typeof(CampaignObjectManager), "_customParties");
        private static readonly FieldInfo Garrisons = GameApi.Field(typeof(CampaignObjectManager), "_garrisonParties");
        private static readonly FieldInfo Others = GameApi.Field(typeof(CampaignObjectManager), "_partiesWithoutPartyComponent");

        private static readonly FieldInfo HeroClan = GameApi.Field(typeof(Hero), "_clan");

        private static readonly Stopwatch Cost = new Stopwatch();
        private static long _updates, _changed, _errors;

        public static string Stats => $"derived lists: {_changed} changed in {_updates} updates, {(_updates > 0 ? Cost.Elapsed.TotalMilliseconds / _updates : 0):F2} ms each, {_errors} errors";
        public static long Errors => _errors;
        public static long Changed => _changed;

        /// <summary>Client, after a state batch.</summary>
        public static void Update()
        {
            if (Campaign.Current == null) return;
            Cost.Start();
            _updates++;
            try
            {
                foreach (MobileParty party in MobileParty.All) party.UpdatePartyComponentFlags();
                new Pass(null).Run();
            }
            catch (Exception ex)
            {
                if (_errors++ < 5) ModLog.Error("[State] Updating the derived lists failed", ex);
            }
            Cost.Stop();
        }

        /// <summary>What differs from the rules here, without changing anything (order does not count).</summary>
        public static List<string> Differences()
        {
            var found = new List<string>();
            new Pass(found).Run();
            return found;
        }

        /// <summary>Members of a list by its owner, in the order they are added.</summary>
        private sealed class Groups<TOwner, T> where TOwner : class
        {
            private static readonly List<T> Empty = new List<T>();
            private readonly Dictionary<TOwner, List<T>> _lists = new Dictionary<TOwner, List<T>>();

            public void Add(TOwner owner, T member)
            {
                if (owner == null) return;
                if (!_lists.TryGetValue(owner, out List<T> list)) _lists[owner] = list = new List<T>();
                list.Add(member);
            }

            public List<T> Of(TOwner owner) => _lists.TryGetValue(owner, out List<T> list) ? list : Empty;
        }

        private sealed class Pass
        {
            private readonly List<string> _differences; // null: bring the lists in line

            public Pass(List<string> differences) => _differences = differences;

            public void Run()
            {
                Campaign campaign = Campaign.Current;
                var partiesIn = new Groups<Settlement, MobileParty>();
                var warParties = new Groups<Clan, WarPartyComponent>();
                var militiaOf = new Dictionary<Settlement, MilitiaPartyComponent>();
                var garrisonOf = new Dictionary<Settlement, GarrisonPartyComponent>();
                var villagersOf = new Dictionary<Village, VillagerPartyComponent>();
                var kinds = new Groups<FieldInfo, MobileParty>();
                foreach (MobileParty party in MobileParty.All)
                {
                    partiesIn.Add(party.CurrentSettlement, party);
                    kinds.Add(KindOf(party), party);
                    switch (party.PartyComponent)
                    {
                        case WarPartyComponent war: warParties.Add(party.ActualClan, war); break;
                        case MilitiaPartyComponent militia when militia.Settlement != null: militiaOf[militia.Settlement] = militia; break;
                        case GarrisonPartyComponent garrison when garrison.Settlement != null: garrisonOf[garrison.Settlement] = garrison; break;
                        case VillagerPartyComponent villagers when villagers.Village != null: villagersOf[villagers.Village] = villagers; break;
                    }
                }
                foreach (FieldInfo kind in new[] { Bandits, Caravans, Patrols, Lords, Militias, Villagers, Customs, Garrisons, Others })
                {
                    Match(kind, campaign.CampaignObjectManager, kinds.Of(kind));
                }

                var heroesIn = new Groups<Settlement, Hero>();
                var supporters = new Groups<Clan, Hero>();
                var companions = new Groups<Clan, Hero>();
                var members = new Groups<Clan, Hero>();
                foreach (Hero hero in campaign.DeadOrDisabledHeroes.Concat(campaign.AliveHeroes))
                {
                    supporters.Add(hero.SupporterOf, hero);
                    if (hero.CompanionOf != null) companions.Add(hero.CompanionOf, hero);
                    else if (HeroClan.GetValue(hero) is Clan clan && clan.StringId != "neutral" && hero.Occupation == Occupation.Lord) members.Add(clan, hero);
                    if (hero.PartyBelongedTo == null && hero.PartyBelongedToAsPrisoner == null) heroesIn.Add(hero.CurrentSettlement, hero);
                }

                var fiefs = new Groups<Clan, Town>();
                foreach (Settlement settlement in Settlement.All)
                {
                    Match(SettlementParties, settlement, partiesIn.Of(settlement));
                    List<Hero> heroes = heroesIn.Of(settlement);
                    Match(SettlementHeroes, settlement, heroes);
                    Match(SettlementNotables, settlement, heroes.Where(h => h.IsNotable).ToList());

                    militiaOf.TryGetValue(settlement, out MilitiaPartyComponent militia);
                    if (settlement.MilitiaPartyComponent != militia && Differs(settlement, "MilitiaPartyComponent")) settlement.MilitiaPartyComponent = militia;
                    if (settlement.Town != null)
                    {
                        fiefs.Add(settlement.Town.OwnerClan, settlement.Town);
                        garrisonOf.TryGetValue(settlement, out GarrisonPartyComponent garrison);
                        if (settlement.Town.GarrisonPartyComponent != garrison && Differs(settlement, "GarrisonPartyComponent")) settlement.Town.GarrisonPartyComponent = garrison;
                    }
                    if (settlement.Village != null)
                    {
                        villagersOf.TryGetValue(settlement.Village, out VillagerPartyComponent villagers);
                        if (settlement.Village.VillagerPartyComponent != villagers && Differs(settlement, "VillagerPartyComponent")) settlement.Village.VillagerPartyComponent = villagers;
                    }
                }

                var clansOf = new Groups<Kingdom, Clan>();
                foreach (Clan clan in Clan.All)
                {
                    clansOf.Add(clan.Kingdom, clan);
                    List<Hero> lords = members.Of(clan);
                    Match(ClanSupporters, clan, supporters.Of(clan));
                    Match(ClanCompanions, clan, companions.Of(clan));
                    Match(ClanAliveLords, clan, lords.Where(h => !h.IsDead).ToList());
                    Match(ClanDeadLords, clan, lords.Where(h => h.IsDead).ToList());
                    Match(ClanHeroes, clan, lords.Concat(companions.Of(clan)).ToList());
                    Match(ClanWarParties, clan, warParties.Of(clan));
                    List<Town> towns = fiefs.Of(clan);
                    Match(ClanVillages, clan, Villages(towns));
                    Match(ClanSettlements, clan, WithVillages(towns));
                    if (Match(ClanFiefs, clan, towns))
                    {
                        ClanDistanceDirty.SetValue(clan, true);
                        clan.CalculateMidSettlement();
                    }
                }
                foreach (Kingdom kingdom in Kingdom.All)
                {
                    List<Clan> clans = clansOf.Of(kingdom);
                    List<Hero> heroes = clans.SelectMany(c => members.Of(c).Concat(companions.Of(c))).ToList();
                    List<Town> towns = clans.SelectMany(fiefs.Of).ToList();
                    Match(KingdomHeroes, kingdom, heroes);
                    Match(KingdomAliveLords, kingdom, heroes.Where(h => h.Occupation == Occupation.Lord && !h.IsDead).ToList());
                    Match(KingdomDeadLords, kingdom, heroes.Where(h => h.Occupation == Occupation.Lord && h.IsDead).ToList());
                    Match(KingdomWarParties, kingdom, clans.SelectMany(warParties.Of).ToList());
                    Match(KingdomTowns, kingdom, towns.Where(t => t.IsTown).ToList());
                    Match(KingdomVillages, kingdom, Villages(towns));
                    Match(KingdomSettlements, kingdom, WithVillages(towns));
                    if (Match(KingdomClans, kingdom, clans) | Match(KingdomFiefs, kingdom, towns))
                    {
                        KingdomDistanceDirty.SetValue(kingdom, true);
                        kingdom.CalculateMidSettlement();
                    }
                }
                Match(Factions, campaign.CampaignObjectManager, Clan.All.Cast<IFaction>().Concat(Kingdom.All).ToList());
            }

            private static List<Village> Villages(List<Town> towns) => towns.SelectMany(t => t.Settlement.BoundVillages).ToList();

            private static List<Settlement> WithVillages(List<Town> towns) =>
                towns.SelectMany(t => new[] { t.Settlement }.Concat(t.Settlement.BoundVillages.Select(v => v.Settlement))).ToList();

            /// <summary>As CampaignObjectManager.AddPartyToAppropriateList.</summary>
            private static FieldInfo KindOf(MobileParty party) =>
                party.IsBandit ? Bandits : party.IsCaravan ? Caravans : party.IsPatrolParty ? Patrols : party.IsLordParty ? Lords
                : party.IsMilitia ? Militias : party.IsVillager ? Villagers : party.IsCustomParty ? Customs : party.IsGarrison ? Garrisons : Others;

            /// <summary>Brings one list in line; true if its members were different and were changed.</summary>
            private bool Match<T>(FieldInfo field, object owner, List<T> wanted) where T : class
            {
                if (!(field.GetValue(owner) is MBList<T> list))
                {
                    if (!Differs(owner, field.Name + " is missing")) return false;
                    field.SetValue(owner, list = new MBList<T>());
                }
                if (Same(list, wanted)) return false;
                if (list.Count == wanted.Count && new HashSet<T>(list).SetEquals(wanted)) return false; // the order means nothing
                if (!Differs(owner, $"{field.Name}: {list.Count} members, by the rules {wanted.Count}; " +
                                    $"extra [{Names(list.Except(wanted))}], missing [{Names(wanted.Except(list))}]")) return false;
                list.Clear();
                list.AddRange(wanted);
                return true;
            }

            private static string Names<T>(IEnumerable<T> items) =>
                string.Join(", ", items.Take(3).Select(i => (i as TaleWorlds.ObjectSystem.MBObjectBase)?.StringId ?? (i as PartyComponent)?.MobileParty?.StringId ?? i?.ToString()));

            private static bool Same<T>(MBList<T> list, List<T> wanted) where T : class
            {
                if (list.Count != wanted.Count) return false;
                for (int i = 0; i < wanted.Count; i++)
                {
                    if (!ReferenceEquals(list[i], wanted[i])) return false;
                }
                return true;
            }

            /// <summary>A difference: reported when only looking (false), otherwise counted and to be changed (true).</summary>
            private bool Differs(object owner, string what)
            {
                if (_differences == null)
                {
                    _changed++;
                    return true;
                }
                _differences.Add($"{(owner as TaleWorlds.ObjectSystem.MBObjectBase)?.StringId ?? owner.GetType().Name}.{what}");
                return false;
            }
        }
    }
}

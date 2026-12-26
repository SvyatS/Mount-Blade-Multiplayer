using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Player id → hero id registry, stored in the campaign save so a returning player gets their hero
    /// back. Present in every co-op campaign (host and clients load the same world).
    /// </summary>
    internal sealed class CoopPlayersBehavior : CampaignBehaviorBase
    {
        private Dictionary<string, string> _heroByPlayer = new Dictionary<string, string>();

        public static CoopPlayersBehavior Current => Campaign.Current?.GetCampaignBehavior<CoopPlayersBehavior>();

        public override void RegisterEvents()
        {
            CampaignEvents.OnSessionLaunchedEvent.AddNonSerializedListener(this, ClientBattles.AddMenus);
            CampaignEvents.OnGameLoadedEvent.AddNonSerializedListener(this, _ =>
            {
                // A joining client takes over its own hero before the map screen is built.
                // It must not change anything else: its world is a copy of the host's.
                CoopSession.OnWorldLoaded();
            });
        }

        public override void SyncData(IDataStore dataStore)
        {
            dataStore.SyncData("mbmp_heroByPlayer", ref _heroByPlayer);
            if (_heroByPlayer == null) _heroByPlayer = new Dictionary<string, string>();
            SyncTradeHistories(dataStore);
        }

        // Hero id → that player's Trade skill purchase history (the game's own dictionary type, which
        // its save system already defines; Trade.PlayerTradeHistory). Saved one record per hero.
        private readonly Dictionary<string, object> _tradeHistories = new Dictionary<string, object>();

        private void SyncTradeHistories(IDataStore dataStore)
        {
            List<string> heroes = dataStore.IsSaving ? _tradeHistories.Keys.ToList() : null;
            dataStore.SyncData("mbmp_tradeHistoryHeroes", ref heroes);
            if (heroes == null) return;
            foreach (string heroId in heroes)
            {
                object history = dataStore.IsSaving ? _tradeHistories[heroId] : null;
                dataStore.SyncData("mbmp_tradeHistory_" + heroId, ref history);
                if (dataStore.IsLoading && history != null) _tradeHistories[heroId] = history;
            }
        }

        public object TradeHistoryOf(string heroId, System.Func<object> create)
        {
            if (!_tradeHistories.TryGetValue(heroId, out object history))
            {
                history = create();
                _tradeHistories[heroId] = history;
            }
            return history;
        }

        public Hero FindHero(string playerId) =>
            _heroByPlayer.TryGetValue(playerId, out string heroId) ? FindHeroById(heroId) : null;

        public void Assign(string playerId, Hero hero)
        {
            _heroByPlayer[playerId] = hero.StringId;
            ModLog.Info($"[Players] {playerId} -> {hero.StringId} ({hero.Name})");
        }

        /// <summary>Removes a player from the registry (test scenarios only).</summary>
        public void Forget(string playerId)
        {
            if (_heroByPlayer.Remove(playerId)) ModLog.Info($"[Players] {playerId} forgotten");
        }

        public static Hero FindHeroById(string heroId) =>
            Campaign.Current.CampaignObjectManager.Find<Hero>(heroId);

        /// <summary>
        /// Whether a player (the host or any client) plays this hero. On a client the registry is the
        /// host's, replicated as behavior state (D20), so it includes players who joined later.
        /// </summary>
        public bool IsPlayerHero(Hero hero) => hero != null && _heroByPlayer.ContainsValue(hero.StringId);

        /// <summary>Heroes of remote players (everyone registered except whoever is the local main hero).</summary>
        public IEnumerable<Hero> RemotePlayerHeroes() =>
            _heroByPlayer.Values.Select(FindHeroById).Where(h => h != null && h != Hero.MainHero);

        /// <summary>
        /// Parties of remote players are never driven by the AI: they move only by their owner's
        /// commands (M2.3) and stand still while the owner is away.
        /// </summary>
        public void TakeControlOfRemoteParties()
        {
            foreach (Hero hero in RemotePlayerHeroes())
            {
                MobileParty party = hero.PartyBelongedTo;
                if (party != null && party.LeaderHero == hero) RemotePlayers.TakeControl(party);
            }
            RemotePlayers.Refresh();
        }
    }
}

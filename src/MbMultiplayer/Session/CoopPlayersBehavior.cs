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
        }

        public Hero FindHero(string playerId) =>
            _heroByPlayer.TryGetValue(playerId, out string heroId) ? FindHeroById(heroId) : null;

        public void Assign(string playerId, Hero hero)
        {
            _heroByPlayer[playerId] = hero.StringId;
            ModLog.Info($"[Players] {playerId} -> {hero.StringId} ({hero.Name})");
        }

        public static Hero FindHeroById(string heroId) =>
            Campaign.Current.CampaignObjectManager.Find<Hero>(heroId);

        /// <summary>Heroes of remote players (everyone registered except whoever is the local main hero).</summary>
        public IEnumerable<Hero> RemotePlayerHeroes() =>
            _heroByPlayer.Values.Select(FindHeroById).Where(h => h != null && h != Hero.MainHero);

        /// <summary>
        /// Parties of remote players must never be driven by the AI: they move only by their owner's
        /// commands (M2). Until then they stand still.
        /// </summary>
        public void DisableRemotePlayerAi()
        {
            foreach (Hero hero in RemotePlayerHeroes())
            {
                MobileParty party = hero.PartyBelongedTo;
                if (party != null && party.LeaderHero == hero && !party.Ai.IsDisabled)
                {
                    party.Ai.DisableAi();
                }
            }
        }
    }
}

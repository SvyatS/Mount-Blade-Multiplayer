using HarmonyLib;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Party.PartyComponents;
using TaleWorlds.Core;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Host side: a remote player's hero in captivity (R21, D29). The game takes and frees that hero
    /// with the rules for AI lords; what it does only for its own player is done here:
    ///   - the party is not destroyed: it waits, inactive and without a leader, where the captors are,
    ///     and the hero leads it again once free;
    ///   - the captors offer a ransom from time to time, at the game's price for its player.
    /// The hero escapes with the daily chance of AI lords, at the latest after <see cref="LongestDays"/>.
    ///
    /// Any other way a player's hero loses the party (it scattered after a defeat, the captors are gone)
    /// ends the same way: a living hero who is not a prisoner leads their party.
    /// </summary>
    [UsesGameApi]
    [HarmonyPatch]
    internal static class RemoteCaptivity
    {
        /// <summary>The game's own limit for its player (PlayerCaptivityCampaignBehavior.MaxDaysOfImprisonment).</summary>
        private const float LongestDays = 7f;

        /// <summary>The captors are still near: the game keeps them off its player for as long.</summary>
        private const float ProtectionHours = 12f;

        private static readonly Action<MobileParty> TeleportAway =
            GameApi.Delegate<Action<MobileParty>>(GameApi.Method(typeof(MobileParty), "TeleportPartyToOutSideOfEncounterRadius"));

        private sealed class Ransom
        {
            public CampaignTime NextOffer;
            public int Offers, Price;

            /// <summary>The offer the player may accept, or 0.</summary>
            public int Open;
        }

        private static readonly Dictionary<Hero, Ransom> Ransoms = new Dictionary<Hero, Ransom>();

        /// <summary>
        /// The party of a player's hero: the one they lead, or the one waiting for them while they are
        /// a prisoner (its component still names the hero as owner). Works on host and client.
        /// </summary>
        public static MobileParty PartyOf(Hero hero)
        {
            if (hero == null) return null;
            MobileParty party = hero.PartyBelongedTo;
            if (party != null && party.LeaderHero == hero) return party;
            return MobileParty.All.FirstOrDefault(p => p.LeaderHero == null && p.PartyComponent is LordPartyComponent lord && lord.Owner == hero);
        }

        // ------------------------------------------------------------ capture

        [HarmonyPrefix]
        [HarmonyPatch(typeof(TakePrisonerAction), "ApplyInternal")]
        private static void BeforeTaken(Hero prisonerCharacter)
        {
            if (!RemotePlayers.IsRemoteHero(prisonerCharacter)) return;
            MobileParty party = PartyOf(prisonerCharacter);
            if (party == null) return;
            RemoteMeetings.End(party, "the player was captured", tellClient: true);
            if (party.CurrentSettlement != null) LeaveSettlementAction.ApplyForParty(party);
            if (party.Army != null)
            {
                if (party.Army.LeaderParty == party) DisbandArmyAction.ApplyByPlayerTakenPrisoner(party.Army);
                party.Army = null;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(TakePrisonerAction), "ApplyInternal")]
        private static void AfterTaken(PartyBase capturerParty, Hero prisonerCharacter)
        {
            if (!RemotePlayers.IsRemoteHero(prisonerCharacter)) return;
            MobileParty party = PartyOf(prisonerCharacter);
            if (party != null) party.IsActive = false;
            Ransoms.Remove(prisonerCharacter);
            ModLog.Info($"[Captivity] {prisonerCharacter.StringId} is a prisoner of {capturerParty.Id}, party {party?.StringId ?? "-"} waits");
            CoopSession.Touch(new object[] { prisonerCharacter, party, party?.PartyComponent, party?.Party, capturerParty }.Where(o => o != null));
        }

        /// <summary>The party of a living player is never destroyed; it waits for its leader, as the main party does.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(DestroyPartyAction), "ApplyInternal")]
        private static bool BeforeDestroyed(MobileParty destroyedParty)
        {
            if (CoopSession.Role != CoopRole.Host || !(destroyedParty?.PartyComponent is LordPartyComponent lord)) return true;
            Hero owner = lord.Owner;
            if (!RemotePlayers.IsRemoteHero(owner) || !owner.IsAlive || PartyOf(owner) != destroyedParty) return true;
            if (destroyedParty.MapEvent != null && !destroyedParty.MapEvent.IsFinalized) destroyedParty.MapEventSide = null;
            destroyedParty.IsActive = false;
            ModLog.Info($"[Captivity] {destroyedParty.StringId} of {owner.StringId} is beaten and waits for its leader");
            return false;
        }

        // ------------------------------------------------------------ while captive

        /// <summary>Every frame on the main thread, after the campaign tick.</summary>
        public static void Tick()
        {
            CoopPlayersBehavior players = CoopPlayersBehavior.Current;
            if (players == null) return;
            foreach (Hero hero in players.RemotePlayerHeroes().ToList())
            {
                if (!hero.IsAlive) continue;
                if (hero.IsPrisoner) TickCaptive(hero);
                else if (hero.PartyBelongedTo?.LeaderHero != hero || !hero.PartyBelongedTo.IsActive) Restore(hero);
            }
        }

        private static void TickCaptive(Hero hero)
        {
            PartyBase captor = hero.PartyBelongedToAsPrisoner;
            if (captor == null || (captor.IsMobile && !captor.MobileParty.IsActive))
            {
                EndCaptivityAction.ApplyByEscape(hero);
                return;
            }
            MobileParty party = PartyOf(hero);
            if (party != null) party.Position = captor.IsSettlement ? captor.Settlement.GatePosition : captor.MobileParty.Position;

            if (NoUseForPrisoner(captor, hero)) EndCaptivityAction.ApplyByPeace(hero);
            else if (hero.CaptivityStartTime.ElapsedDaysUntilNow >= LongestDays) EndCaptivityAction.ApplyByEscape(hero);
            else TickRansom(hero, captor);
        }

        private static bool NoUseForPrisoner(PartyBase captor, Hero hero) =>
            !FactionManager.IsAtWarAgainstFaction(captor.MapFaction, hero.MapFaction)
            || (captor.IsSettlement ? captor.Settlement.IsVillage : captor.MobileParty.IsVillager || captor.MobileParty.IsCaravan);

        private static void TickRansom(Hero hero, PartyBase captor)
        {
            if (!Ransoms.TryGetValue(hero, out Ransom ransom)) Ransoms[hero] = ransom = new Ransom { NextOffer = NextOffer(captor) };
            if (ransom.NextOffer.IsFuture) return;
            ransom.NextOffer = NextOffer(captor);
            ransom.Price = ransom.Offers == 0 ? FirstPrice(hero, captor) : Math.Max(1, (int)(ransom.Price * 0.8f));
            ransom.Offers++;
            if (MBRandom.RandomFloat < 0.5f && captor.MapEvent == null) Offer(hero, ransom);
        }

        private static void Offer(Hero hero, Ransom ransom)
        {
            if (ransom.Price > hero.Gold) return;
            ransom.Open = ransom.Price;
            ModLog.Info($"[Captivity] {hero.StringId} is offered freedom for {ransom.Open}");
            CoopSession.SendToHero(hero, new CaptivityMessage { Kind = CaptivityKind.Offer, Gold = ransom.Open });
        }

        /// <summary>As PlayerCaptivityCampaignBehavior.CheckCaptivityChange.</summary>
        private static CampaignTime NextOffer(PartyBase captor)
        {
            float hours = (0.4f + Campaign.Current.PlayerProgress * 0.4f) * CampaignTime.HoursInDay;
            hours *= captor.IsSettlement ? 2f : captor.LeaderHero != null ? 1.5f : 1f;
            return CampaignTime.HoursFromNow(hours * (0.5f + MBRandom.RandomFloat));
        }

        /// <summary>As PlayerCaptivity.GetPlayerRansomValue.</summary>
        private static int FirstPrice(Hero hero, PartyBase captor)
        {
            float price = (MBRandom.RandomFloat * 0.5f + 0.5f) * (hero.Gold * 0.05f + 300f);
            if (captor.IsSettlement) price *= captor.Settlement.MapFaction.IsKingdomFaction ? 4f : 2f;
            else if (captor.MobileParty.IsLordParty) price *= 2f;
            if (hero.GetPerkValue(DefaultPerks.Trade.ManOfMeans)) price *= 1f + DefaultPerks.Trade.ManOfMeans.SecondaryBonus;
            return (int)price;
        }

        /// <summary>The player pays the ransom. Returns an error, or null when freed.</summary>
        public static string Accept(Hero hero, int gold)
        {
            if (hero == null || !hero.IsPrisoner) return "the player is not a prisoner";
            if (!Ransoms.TryGetValue(hero, out Ransom ransom) || ransom.Open <= 0 || ransom.Open != gold) return "there is no such offer";
            if (hero.Gold < gold) return "not enough gold";
            Hero captor = hero.PartyBelongedToAsPrisoner?.LeaderHero;
            GiveGoldAction.ApplyBetweenCharacters(hero, null, gold, disableNotification: true);
            EndCaptivityAction.ApplyByRansom(hero, captor);
            return null;
        }

        // ------------------------------------------------------------ free again

        private static void Restore(Hero hero)
        {
            MobileParty party = PartyOf(hero);
            if (party == null || party.MapEvent != null) return;
            bool wasCaptive = Ransoms.Remove(hero); // every prisoner has an entry (TickRansom)
            if (hero.StayingInSettlement != null) LeaveSettlementAction.ApplyForCharacterOnly(hero);
            if (!hero.IsActive) hero.ChangeState(Hero.CharacterStates.Active);
            if (hero.PartyBelongedTo != party) party.Party.AddElementToMemberRoster(hero.CharacterObject, 1, insertAtFront: true);
            if (party.LeaderHero != hero) party.ChangePartyLeader(hero);
            party.IsActive = true;
            RemotePlayers.Refresh();
            RemotePlayers.TakeControl(party);
            TeleportAway(party);
            party.IgnoreForHours(ProtectionHours);
            if (wasCaptive)
            {
                PlayerContext.Scope scope = PlayerContext.Enter(hero);
                try
                {
                    SkillLevelingManager.OnMainHeroReleasedFromCaptivity(Math.Min(hero.CaptivityStartTime.ElapsedHoursUntilNow, LongestDays * CampaignTime.HoursInDay));
                }
                finally
                {
                    PlayerContext.Exit(scope);
                }
            }
            party.Party.SetVisualAsDirty();
            ModLog.Info($"[Captivity] {hero.StringId} leads {party.StringId} again at {party.Position.X:F1},{party.Position.Y:F1}");
            CoopSession.Touch(new object[] { hero, party, party.PartyComponent, party.Party });
        }

        public static void Clear() => Ransoms.Clear();

#if DEBUG
        /// <summary>Test scenarios: the captors make an offer now.</summary>
        public static void OfferNow(Hero hero)
        {
            if (!Ransoms.TryGetValue(hero, out Ransom ransom)) Ransoms[hero] = ransom = new Ransom { NextOffer = NextOffer(hero.PartyBelongedToAsPrisoner) };
            ransom.Price = FirstPrice(hero, hero.PartyBelongedToAsPrisoner);
            Offer(hero, ransom);
        }
#endif
    }
}

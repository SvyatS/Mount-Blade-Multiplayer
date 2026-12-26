using HarmonyLib;
using MbMultiplayer.Core.Commands;
using MbMultiplayer.Core.Protocol;
using MbMultiplayer.Diagnostics;
using System;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Client side of captivity (R21, D29): the host decides everything; the client sees through
    /// replication that its hero is a prisoner and shows the game's waiting menu, with the camera on
    /// the captors, until the hero is free. The game's own captivity schedule does not run here
    /// (the client never ticks the campaign).
    /// </summary>
    [UsesGameApi]
    internal static class ClientCaptivity
    {
        private static readonly AccessTools.FieldRef<PlayerCaptivity, PartyBase> CaptorOf =
            GameApi.FieldRef<PlayerCaptivity, PartyBase>("_captorParty");
        private static readonly AccessTools.FieldRef<PlayerCaptivity, CampaignTime> StartOf =
            GameApi.FieldRef<PlayerCaptivity, CampaignTime>("_captivityStartTime");

        private static Action<IMessage> _send;
        private static PartyBase _captor;
        private static bool _offerShown;

        /// <summary>The ransom offered and not answered yet, or 0.</summary>
        public static int OfferedRansom { get; private set; }

        public static PartyBase Captor => _captor;

        public static void Attach(Action<IMessage> send)
        {
            _send = send;
            _captor = null;
            _offerShown = false;
            OfferedRansom = 0;
        }

        /// <summary>Every frame on the map. True while captivity owns the screen.</summary>
        public static bool Tick()
        {
            Hero hero = Hero.MainHero;
            PartyBase captor = hero != null && hero.IsPrisoner ? hero.PartyBelongedToAsPrisoner : null;
            if (captor == null)
            {
                if (_captor != null) End();
                return false;
            }
            string menu = captor.IsSettlement ? "settlement_wait" : "prisoner_wait";
            string open = Campaign.Current.CurrentMenuContext?.GameMenu?.StringId;
            if (captor == _captor && open == menu) return true;

            if (Campaign.Current.ConversationManager.IsConversationInProgress)
            {
                Campaign.Current.ConversationManager.EndConversation();
                return true;
            }
            if (PlayerEncounter.Current != null)
            {
                PlayerEncounter.Finish();
                return true;
            }
            if (captor != _captor)
            {
                ModLog.Info($"[Captivity] Prisoner of {captor.Id} ({captor.Name})");
                _captor = captor;
                CaptorOf(Campaign.Current.PlayerCaptivity) = captor;
                StartOf(Campaign.Current.PlayerCaptivity) = hero.CaptivityStartTime;
                captor.SetAsCameraFollowParty();
            }
            if (open == null) GameMenu.ActivateGameMenu(menu);
            else GameMenu.SwitchToMenu(menu);
            return true;
        }

        private static void End()
        {
            ModLog.Info($"[Captivity] Free again (was a prisoner of {_captor.Id})");
            _captor = null;
            CaptorOf(Campaign.Current.PlayerCaptivity) = null;
            if (_offerShown) InformationManager.HideInquiry();
            _offerShown = false;
            OfferedRansom = 0;
            if (Campaign.Current.CurrentMenuContext != null) GameMenu.ExitToLast();
            PartyBase.MainParty.SetAsCameraFollowParty();
            ModLog.Show("You are free again");
        }

        public static void OnMessage(CaptivityMessage message)
        {
            ModLog.Info($"[Captivity] <- host: {message}");
            if (message.Kind != CaptivityKind.Offer || Hero.MainHero?.IsPrisoner != true) return;
            OfferedRansom = message.Gold;
            _offerShown = true;
            var text = new TextObject(Hero.MainHero.PartyBelongedToAsPrisoner?.IsSettlement == true
                ? "{=pFzj52dE}You spend long hours in the sunless dank of the dungeon, more than you can count. Suddenly one of your captors enters your cell with an offer; he proposes to free you in return for {MONEY_AMOUNT}{GOLD_ICON} of your hidden wealth. You decide to..."
                : "{=j5OqFCa6}After painful days of being dragged about as a prisoner, suddenly one of your captors comes near you with an offer; he proposes to free you in return for {MONEY_AMOUNT}{GOLD_ICON} of your hidden wealth. You decide to...");
            text.SetTextVariable("MONEY_AMOUNT", message.Gold);
            text.SetTextVariable("GOLD_ICON", "{=!}<img src=\"General\\Icons\\Coin@2x\" extend=\"6\">");
            InformationManager.ShowInquiry(new InquiryData(
                new TextObject("{=ho5EndaV}Decision").ToString(), text.ToString(), true, true,
                new TextObject("{=Y94H6XnK}Accept").ToString(), new TextObject("{=cOgmdp9e}Decline").ToString(),
                Accept, Decline));
        }

        public static void Accept()
        {
            if (OfferedRansom > 0) _send?.Invoke(new CaptivityMessage { Kind = CaptivityKind.Accept, Gold = OfferedRansom });
            Decline();
        }

        private static void Decline()
        {
            _offerShown = false;
            OfferedRansom = 0;
        }
    }
}

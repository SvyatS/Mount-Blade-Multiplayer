using MbMultiplayer.Core.Commands;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Messages for a remote player (M2.6): what the game tells "the player" while the host runs it as
    /// that player goes to their screen (HostWhileSwitchedPatches).
    /// </summary>
    internal static class PlayerNotices
    {
        /// <summary>Messages shown on this client (tests).</summary>
        public static int Shown { get; private set; }

        /// <summary>The last one that was not a line in the log (tests).</summary>
        public static string LastQuick { get; private set; } = "";

        public static void Send(Hero player, string text, uint color, bool quick)
        {
            if (string.IsNullOrWhiteSpace(text)) return; // the game sends empty ones too
            CoopSession.SendToHero(player, new PlayerNotice { Quick = quick, Color = color, Text = text });
        }

        public static void Show(PlayerNotice notice)
        {
            Shown++;
            if (Shown <= 50) ModLog.Info($"[Context] <- host: {notice}");
            if (!notice.Quick)
            {
                InformationManager.DisplayMessage(new InformationMessage(notice.Text, Color.FromUint(notice.Color)));
                return;
            }
            LastQuick = notice.Text;
            // As a value: the text itself may hold braces, which a TextObject would read as variables.
            var text = new TextObject("{=!}{MBMP_NOTICE}");
            text.SetTextVariable("MBMP_NOTICE", notice.Text);
            MBInformationManager.AddQuickInformation(text);
        }
    }
}

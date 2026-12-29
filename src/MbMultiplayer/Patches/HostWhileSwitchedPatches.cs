using HarmonyLib;
using MbMultiplayer.Session;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace MbMultiplayer.Patches
{
    /// <summary>
    /// Host side: while the game runs as a remote player (PlayerContext), what it does for "the player"
    /// beyond the world — the camera, the map screen's army overlay, tracked map objects, messages and
    /// map notices — belongs to that player's screen, not the host's. It is dropped on the host (the
    /// client derives its own screen from the replicated world); messages go to that player
    /// (PlayerNotices), map notices are only logged.
    /// </summary>
    [HarmonyPatch]
    internal static class HostWhileSwitchedPatches
    {
        private static bool Allowed => !PlayerContext.IsSwitched;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Campaign), nameof(Campaign.CameraFollowParty), MethodType.Setter)]
        private static bool Camera() => Allowed;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MapState), nameof(MapState.OnJoinArmy))]
        private static bool JoinArmy() => Allowed;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MapState), nameof(MapState.OnLeaveArmy))]
        private static bool LeaveArmy() => Allowed;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MapState), nameof(MapState.OnDispersePlayerLeadedArmy))]
        private static bool DisperseArmy() => Allowed;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MapState), nameof(MapState.OnArmyCreated))]
        private static bool ArmyCreated() => Allowed;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(VisualTrackerManager), nameof(VisualTrackerManager.RegisterObject))]
        private static bool Track() => Allowed;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(VisualTrackerManager), nameof(VisualTrackerManager.RemoveTrackedObject))]
        private static bool Untrack() => Allowed;

        private static int _logged;

        private static bool Drop(string kind, string text)
        {
            if (Allowed) return true;
            if (_logged++ < 50) ModLog.Info($"[Context] {kind} for {PlayerContext.Current?.StringId} not shown on the host: {text}");
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InformationManager), nameof(InformationManager.DisplayMessage))]
        private static bool Message(InformationMessage message)
        {
            if (!Allowed && message != null) PlayerNotices.Send(PlayerContext.Current, message.Information, message.Color.ToUnsignedInteger(), quick: false);
            return Drop("message", message?.Information);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MBInformationManager), nameof(MBInformationManager.AddQuickInformation))]
        private static bool QuickInformation(TextObject message)
        {
            if (!Allowed) PlayerNotices.Send(PlayerContext.Current, message?.ToString(), 0xFFFFFFFF, quick: true);
            return Drop("quick information", message?.ToString());
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CampaignInformationManager), nameof(CampaignInformationManager.NewMapNoticeAdded))]
        private static bool MapNotice(InformationData informationData) => Drop("map notice", informationData?.GetType().Name);
    }
}

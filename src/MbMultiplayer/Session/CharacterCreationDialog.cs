using MbMultiplayer.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Temporary character creation for joining players (M1.4): culture, gender, name, clan name.
    /// The full game character creation (appearance, background, skills) comes later.
    ///
    /// MBMP_CHARACTER="Name|Clan|culture|m/f" skips the dialogs for automated runs.
    /// </summary>
    internal static class CharacterCreationDialog
    {
        private static readonly Dictionary<string, string> CultureNames = new Dictionary<string, string>
        {
            ["empire"] = "Empire",
            ["aserai"] = "Aserai",
            ["sturgia"] = "Sturgia",
            ["vlandia"] = "Vlandia",
            ["battania"] = "Battania",
            ["khuzait"] = "Khuzait",
        };

        public static void Show(Action<CharacterSpec> onDone, Action onCancel)
        {
            string auto = Environment.GetEnvironmentVariable("MBMP_CHARACTER");
            if (!string.IsNullOrEmpty(auto))
            {
                string[] p = auto.Split('|');
                onDone(new CharacterSpec
                {
                    Name = p.ElementAtOrDefault(0) ?? "Player",
                    ClanName = p.ElementAtOrDefault(1) ?? "Player clan",
                    CultureId = p.ElementAtOrDefault(2) ?? "vlandia",
                    IsFemale = p.ElementAtOrDefault(3) == "f",
                });
                return;
            }

            var spec = new CharacterSpec();
            var cultures = PlayerHeroFactory.Cultures
                .Select(id => new InquiryElement(id, CultureNames.TryGetValue(id, out string n) ? n : id, null))
                .ToList();

            MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                "New character", "You are new in this world. Choose your culture.", cultures,
                isExitShown: true, minSelectableOptionCount: 1, maxSelectableOptionCount: 1, "Next", "Cancel",
                selected =>
                {
                    spec.CultureId = (string)selected[0].Identifier;
                    AskGender(spec, onDone, onCancel);
                },
                _ => onCancel()));
        }

        private static void AskGender(CharacterSpec spec, Action<CharacterSpec> onDone, Action onCancel)
        {
            InformationManager.ShowInquiry(new InquiryData(
                "New character", "Gender", true, true, "Male", "Female",
                () => { spec.IsFemale = false; AskName(spec, onDone, onCancel); },
                () => { spec.IsFemale = true; AskName(spec, onDone, onCancel); }));
        }

        private static void AskName(CharacterSpec spec, Action<CharacterSpec> onDone, Action onCancel)
        {
            InformationManager.ShowTextInquiry(new TextInquiryData(
                "New character", "Your name", true, true, "Next", "Cancel",
                name =>
                {
                    spec.Name = name.Trim();
                    AskClanName(spec, onDone, onCancel);
                },
                onCancel,
                textCondition: ValidateText,
                defaultInputText: LocalPlayer.Name));
        }

        private static void AskClanName(CharacterSpec spec, Action<CharacterSpec> onDone, Action onCancel)
        {
            InformationManager.ShowTextInquiry(new TextInquiryData(
                "New character", "Your clan's name", true, true, "Join", "Cancel",
                clan =>
                {
                    spec.ClanName = clan.Trim();
                    onDone(spec);
                },
                onCancel,
                textCondition: ValidateText,
                defaultInputText: spec.Name));
        }

        private static Tuple<bool, string> ValidateText(string text)
        {
            string t = text?.Trim() ?? "";
            return t.Length >= 1 && t.Length <= 40
                ? new Tuple<bool, string>(true, null)
                : new Tuple<bool, string>(false, "1-40 characters");
        }
    }
}

using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Tests.Translation;

public sealed class GlossaryNameDetectorTests
{
    [Fact]
    public void RecurringSpeakersKatakanaAndMidSentenceCapitalsBecomePendingSuggestionsUntilDecided()
    {
        IReadOnlyList<DetectedGlossaryTerm> detected = GlossaryNameDetector.Detect(
        [
            "アリス「行こう」\n【ボブ】待って",
            "アリス：エクスカリバーを抜いた",
            "【ボブ】エクスカリバーだ！",
            "HP: 100",
            "HP: 90",
            "Then we met Lady Morgana at the gate.",
            "Ask Lady Morgana. Then leave.",
            "Then go.",
        ]);

        Assert.Equal(
        [
            ("Lady Morgana", GlossarySuggestionKind.CapitalizedName),
            ("アリス", GlossarySuggestionKind.Speaker),
            ("エクスカリバー", GlossarySuggestionKind.Katakana),
            ("ボブ", GlossarySuggestionKind.Speaker),
        ], detected.Select(term => (term.Source, term.Kind)));

        // Suggestions stay out of the glossary until accepted; a rejected term is never proposed again.
        ProfileDocument profile = ProfileGlossary.MergeSuggestions(
            ProfileDocument.Create("Game", "ja", "zh-Hans"), detected);
        Assert.Empty(ProfileGlossary.Read(profile));
        profile = ProfileGlossary.Accept(profile,
            new ProfileGlossaryEntry("アリス", "爱丽丝", "Profile", false, true, string.Empty));
        profile = ProfileGlossary.Reject(profile, "ボブ");
        profile = ProfileGlossary.MergeSuggestions(profile, detected);

        Assert.Equal("爱丽丝", Assert.Single(ProfileGlossary.Read(profile)).Target);
        Assert.Equal(
            ["Lady Morgana", "エクスカリバー"],
            ProfileGlossary.ReadSuggestions(profile)
                .Where(item => item.Status == GlossarySuggestionStatus.Pending)
                .Select(item => item.Source));
        Assert.Contains(ProfileGlossary.ReadSuggestions(profile),
            item => item is { Source: "ボブ", Status: GlossarySuggestionStatus.Rejected });
        Assert.Throws<KeyNotFoundException>(() => ProfileGlossary.Reject(profile, "アリス"));
    }
}

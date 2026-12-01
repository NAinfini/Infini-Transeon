using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Storage;

namespace InfiniTranseon.Core.Runtime;

/// <summary>
/// Lays out the in-game history panel as one more overlay region, so the existing overlay
/// compositor draws it like any translation: newest pair at the top, the source on one shrinking
/// row and its translation on a wrapping row below it, on the right side of the target.
/// </summary>
public static class OverlayHistoryPanel
{
    /// <summary>The panel's overlay region identity; never a profile region identity.</summary>
    public static readonly Guid RegionId = Guid.Parse("6f1d3c52-8a4e-4b7f-9c0d-2e5b7a91c4f3");

    // The overlay payload carries at most MaxOverlayCharsPerTarget characters per target and the
    // translations on screen need their share, so the panel uses at most half of it.
    private const int MaximumRowCharacters = 120;
    private static readonly int MaximumEntries =
        RuntimeCapabilities.VersionOne.MaxOverlayCharsPerTarget / 2 / (2 * MaximumRowCharacters);

    public static OverlayRegionSnapshot? Create(
        IReadOnlyList<RecentTranslationEntry> newestFirst,
        int entryCount,
        int targetPixelWidth,
        int targetPixelHeight)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        RecentTranslationEntry[] entries = newestFirst
            .Where(entry => entry.Translations.Count > 0)
            .Take(Math.Clamp(entryCount, 0, MaximumEntries))
            .ToArray();
        if (entries.Length == 0) return null;

        int left = targetPixelWidth * 62 / 100;
        int top = targetPixelHeight * 5 / 100;
        int width = Math.Max(1, targetPixelWidth - left - targetPixelWidth * 2 / 100);
        int height = Math.Max(1, targetPixelHeight * 90 / 100);
        // Source row: one unit; translation row: two units, so longer translations wrap.
        int unit = Math.Max(1, height / (entries.Length * 3));
        var lines = new List<OverlayTextLine>(entries.Length * 2);
        int y = top;
        foreach (RecentTranslationEntry entry in entries)
        {
            lines.Add(new OverlayTextLine(Flatten(entry.SourceText),
                new OverlayPixelRect(left, y, width, unit)));
            lines.Add(new OverlayTextLine(Flatten(entry.Translations[0]),
                new OverlayPixelRect(left, y + unit, width, unit * 2), SourceLineCount: 2));
            y += unit * 3;
        }
        var style = new OverlayRegionStyleSnapshot(
            OverlayBackgroundTreatment.Opaque,
            OverlayTextAlignment.Left,
            BackgroundColor: "#D8101418",
            TextColor: "#FFFFFFFF",
            Opacity: 0.85,
            BlurRadius: 0,
            Padding: 6,
            PreferredFontSize: 18,
            MinimumFontSize: 10,
            MaximumLines: 2)
        {
            CrossfadeMilliseconds = 0,
            MinimumDwellMilliseconds = 0,
        };
        return new OverlayRegionSnapshot(
            RegionId,
            new OverlayPixelRect(left, top, width, height),
            style,
            [new OverlaySlotSnapshot(RegionId, 0, OverlaySlotState.Success, lines, "history")]);
    }

    private static string Flatten(string value)
    {
        string flat = string.Join(' ', value.Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flat.Length <= MaximumRowCharacters ? flat : flat[..(MaximumRowCharacters - 1)] + "…";
    }
}

using System.Runtime.Versioning;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Profiles;

namespace InfiniTranseon.Core.Tests.Ocr;

public sealed class PostProcessingTests
{
    [Fact]
    public void KeyValueRowsPreserveUserExpectedLineBreaks()
    {
        TextLine[] lines =
        [
            Line("Attack:100", 0.1),
            Line("Defense:100", 0.2),
            Line("Health:200", 0.3),
        ];
        var policy = new LineBreakPolicy(LineBreakMode.KeyValueRows);

        ProcessedOcrText result = new LineLayoutProcessor().Process(lines, policy);

        Assert.Equal("Attack:100\nDefense:100\nHealth:200", result.NormalizedText);
        Assert.Equal(3, result.TranslationSegments.Count);
    }

    [Fact]
    public void CjkPunctuationAndMixedScriptsArePreservedWhenJoiningWrappedLines()
    {
        TextLine[] lines =
        [
            Line("勇者は言った、", 0.1),
            Line("Attackを上げよう。", 0.2),
        ];
        var policy = new LineBreakPolicy(LineBreakMode.JoinParagraph);

        ProcessedOcrText result = new LineLayoutProcessor().Process(lines, policy);

        Assert.Equal("勇者は言った、Attackを上げよう。", result.NormalizedText);
    }

    [Fact]
    public void WrappedLinesOfAParagraphJoinWhileStandaloneLinesStaySeparate()
    {
        static TextLine At(string text, double x, double y, double width) =>
            new(text, new NormalizedRect(x, y, width, 0.04), 0.99);
        TextLine[] lines =
        [
            At("Contents", 0.05, 0.05, 0.1),
            At("Let's try some simple Python commands. Start the interpreter and (It shouldn't", 0.3, 0.05, 0.6),
            At("Origins", 0.05, 0.1, 0.08),
            At("take long.) The interpreter acts as a simple calculator: you can type in", 0.3, 0.1, 0.6),
            At("Python expressions and it will write the value.", 0.3, 0.15, 0.5),
            At("Numbers", 0.3, 0.2, 0.1),
            At("spam = 1 # and this is the second comment", 0.3, 0.25, 0.6),
            At("# ... and now a third", 0.3, 0.3, 0.3),
            At(">>> 2 + 2", 0.3, 0.35, 0.1),
            // Boxed apart from its prompt line, with the space after '#' lost.
            At("#2 to the power of 7", 0.45, 0.35, 0.2),
            At("4", 0.3, 0.4, 0.02),
            At("2024", 0.05, 0.45, 0.05),
            // Game menu choices with a key hint are text, not calls.
            At("はい(Y)", 0.7, 0.6, 0.08),
            At("No(N)", 0.7, 0.8, 0.08),
        ];

        ProcessedOcrText result = new LineLayoutProcessor().Process(
            lines, new LineBreakPolicy(LineBreakMode.PreserveLines));

        // Code and the printed result under it stay as they are on screen; a number elsewhere is kept.
        Assert.Equal(
            ["Contents",
             "Let's try some simple Python commands. Start the interpreter and (It shouldn't take long.) " +
                "The interpreter acts as a simple calculator: you can type in Python expressions and it will write the value.",
             "Origins", "Numbers", "2024", "はい(Y)", "No(N)"],
            result.Lines.Select(line => line.NormalizedText));
        Assert.Equal(5, result.CodeLineCount);
        ProcessedOcrLine paragraph = result.Lines[1];
        Assert.Equal(3, paragraph.LineCount);
        Assert.Equal(
            [0.3, 0.05, 0.6, 0.14],
            new[] { paragraph.Bounds.X, paragraph.Bounds.Y, paragraph.Bounds.Width, paragraph.Bounds.Height }
                .Select(value => Math.Round(value, 6)));
    }

    [Fact]
    public void DuplicateLabelsAndSymbolOnlyNoiseAreSuppressed()
    {
        TextLine[] lines =
        [
            new("Menu", new NormalizedRect(0.1, 0.1, 0.2, 0.05), 0.99),
            new("Menu", new NormalizedRect(0.101, 0.101, 0.2, 0.05), 0.98),
            Line("★★★", 0.3),
        ];

        ProcessedOcrText result = new LineLayoutProcessor().Process(
            lines,
            new LineBreakPolicy(LineBreakMode.PreserveLines));

        Assert.Equal("Menu", result.NormalizedText);
        Assert.Single(result.Lines);
    }

    [Fact]
    public void SpeakerNameIsSeparatedWithoutDestroyingPunctuation()
    {
        ProcessedOcrText result = new LineLayoutProcessor().Process(
            [Line("Alice: Wait—now!", 0.1)],
            new LineBreakPolicy(LineBreakMode.PreserveLines));

        Assert.Equal("Alice", result.Speaker);
        Assert.Equal("Wait—now!", result.NormalizedText);
    }

    [Fact]
    public void ConservativeCorrectionUsesGlossaryButProtectsRiskyTokens()
    {
        var correction = new ConservativeCorrectionService(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Defnese"] = "Defense",
                ["Xylphoria"] = "Sylphoria",
                ["HP"] = "Health",
                ["100"] = "one hundred",
                ["Aeris"] = "Aerith",
            },
            new HashSet<string>(["Aeris"], StringComparer.OrdinalIgnoreCase));

        Assert.Equal("Defense", correction.Correct("Defnese", 0.99, enabled: true));
        Assert.Equal("Xylphoria", correction.Correct("Xylphoria", 0.60, enabled: true));
        Assert.Equal("HP", correction.Correct("HP", 0.99, enabled: true));
        Assert.Equal("100", correction.Correct("100", 0.99, enabled: true));
        Assert.Equal("Aeris", correction.Correct("Aeris", 0.99, enabled: true));
        Assert.Equal("Defnese", correction.Correct("Defnese", 0.99, enabled: false));
    }

    [Fact]
    public void SensitiveSourceTextNeverLeaksThroughDiagnosticsOrToString()
    {
        ProcessedOcrText result = new LineLayoutProcessor().Process(
            [Line("private dialogue", 0.1)],
            new LineBreakPolicy(LineBreakMode.PreserveLines));

        Assert.Equal("private dialogue", result.OriginalText.Value);
        Assert.DoesNotContain("private", result.OriginalText.ToString(), StringComparison.Ordinal);
        Assert.Equal("private dialogue".Length, result.Diagnostic.Length);
        Assert.Equal(64, result.Diagnostic.Sha256.Length);
    }

    [Fact]
    public void TypewriterTextRequiresStableFramesButForcesProgressAtMaximumWait()
    {
        var stabilizer = new TextStabilizer(new TextStabilizerOptions(
            StableFrameCount: 2,
            MinimumDelay: TimeSpan.FromMilliseconds(100),
            MaximumWait: TimeSpan.FromMilliseconds(500)));
        DateTimeOffset start = DateTimeOffset.UnixEpoch;

        Assert.False(stabilizer.Observe("H", start, generation: 1).IsStable);
        Assert.False(stabilizer.Observe("He", start.AddMilliseconds(100), generation: 1).IsStable);
        StabilizedText forced = stabilizer.Observe("Hel", start.AddMilliseconds(600), generation: 1);
        Assert.True(forced.IsStable);
        Assert.True(forced.ForcedProgress);
        Assert.False(stabilizer.Observe("Hello", start.AddMilliseconds(700), generation: 2).IsStable);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ReadCacheKnowsAMovedLineButNotAChangedOne()
    {
        // A line of strokes about two pixels wide drawn at four times the size and box-filtered
        // down, as the window's resampling does: the same line moved by a fraction of a pixel, cropped with other margins
        // and with a sliver of the line above, is known; one more stroke (a comma) is not.
        var cache = new PaddleOcrEngine.VisionReadCache(16, 32);
        cache.Store(PaddleOcrEngine.Ink.Of(LineCrop(0, 0, 8, comma: false, sliver: false)), "known");

        Assert.Equal("known", cache.Find(PaddleOcrEngine.Ink.Of(LineCrop(2, 1, 6, comma: false, sliver: false))));
        Assert.Equal("known", cache.Find(PaddleOcrEngine.Ink.Of(LineCrop(3, 2, 8, comma: false, sliver: true))));
        Assert.Null(cache.Find(PaddleOcrEngine.Ink.Of(LineCrop(2, 1, 8, comma: true, sliver: false))));
    }

    [SupportedOSPlatform("windows")]
    private static RgbImage LineCrop(int shiftX, int shiftY, int margin, bool comma, bool sliver)
    {
        const int scale = 4, width = 240, height = 24;
        int cropWidth = width + 2 * margin, cropHeight = height + 2 * margin;
        bool[,] dark = new bool[cropWidth * scale, cropHeight * scale];
        void Fill(int x, int y, int w, int h)
        {
            for (int yy = y; yy < y + h; yy++)
                for (int xx = x; xx < x + w; xx++)
                    if (xx >= 0 && yy >= 0 && xx < dark.GetLength(0) && yy < dark.GetLength(1)) dark[xx, yy] = true;
        }

        int left = margin * scale + shiftX, top = margin * scale + shiftY;
        var random = new Random(7);
        for (int x = 0; x < (width - 8) * scale; x += 6 * scale)
        {
            int stem = 7 + random.Next(3), rise = random.Next(2) == 0 ? 0 : 6 * scale;
            Fill(left + x, top + 6 * scale - rise, stem, (12 * scale) + rise);
            Fill(left + x, top + 6 * scale, 4 * scale, 7);
        }
        if (comma) Fill(left + (20 * 6 * scale) + 16, top + 14 * scale, 7, 4 * scale);
        if (sliver) Fill(0, 0, cropWidth * scale, 2 * scale);

        var image = new RgbImage(cropWidth, cropHeight);
        for (int y = 0; y < cropHeight; y++)
            for (int x = 0; x < cropWidth; x++)
            {
                int count = 0;
                for (int yy = 0; yy < scale; yy++)
                    for (int xx = 0; xx < scale; xx++)
                        count += dark[x * scale + xx, y * scale + yy] ? 1 : 0;
                byte shade = (byte)(250 - (220 * count / (scale * scale)));
                image.Pixels[(y * cropWidth + x) * 3] = shade;
                image.Pixels[(y * cropWidth + x) * 3 + 1] = shade;
                image.Pixels[(y * cropWidth + x) * 3 + 2] = shade;
            }
        return image;
    }

    private static TextLine Line(string text, double top) =>
        new(text, new NormalizedRect(0.1, top, 0.8, 0.05), 0.99);
}

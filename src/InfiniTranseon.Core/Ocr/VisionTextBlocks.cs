using System.Text.Json;

namespace InfiniTranseon.Core.Ocr;

/// <summary>
/// Reads a block of text from an RGB image with the vision OCR model and returns its lines joined by
/// <c>\n</c>, or null when this machine has no vision model loaded (no usable GPU).
/// </summary>
public delegate ValueTask<string?> VisionBlockReader(
    int width,
    int height,
    byte[] rgb,
    int maximumOutputCharacters,
    CancellationToken cancellationToken);

/// <summary>The grouping values in <c>vision-ocr.json</c>; see that file for units and meaning.</summary>
internal sealed record VisionOcrTuning(
    double LineGap,
    double LineSizeRatio,
    double Padding,
    int MaximumOutputCharacters)
{
    private const string Resource = "InfiniTranseon.Core.Ocr.vision-ocr.json";

    internal static VisionOcrTuning Default { get; } = Load();

    private static VisionOcrTuning Load()
    {
        using Stream stream = typeof(VisionOcrTuning).Assembly.GetManifestResourceStream(Resource) ??
            throw new InvalidDataException("The vision OCR tuning data is missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        Dictionary<string, double> values = document.RootElement.GetProperty("values").EnumerateArray()
            .ToDictionary(value => value.GetProperty("id").GetString()!, value => value.GetProperty("value").GetDouble());
        return new VisionOcrTuning(
            values["lineGap"],
            values["lineSizeRatio"],
            values["padding"],
            (int)values["maximumOutputCharacters"]);
    }
}

/// <summary>
/// Groups detected lines into the blocks the vision model reads. A line joins the block whose last
/// line it continues: same orientation, overlapping across the reading direction, close along it and
/// of a similar size. Detection order is reading order (top to bottom; columns right to left), so the
/// blocks and the lines inside each keep it.
/// </summary>
internal static class VisionTextBlocks
{
    internal static List<List<TextBox>> Group(IReadOnlyList<TextBox> boxes, VisionOcrTuning tuning)
    {
        var blocks = new List<List<TextBox>>();
        foreach (TextBox box in boxes)
        {
            List<TextBox>? block = blocks.LastOrDefault(candidate => Continues(candidate[^1], box, tuning));
            if (block is null)
                blocks.Add([box]);
            else
                block.Add(box);
        }

        return blocks;
    }

    private static bool Continues(TextBox last, TextBox next, VisionOcrTuning tuning)
    {
        if (last.IsTall != next.IsTall)
            return false;
        // Measured across the text: height for a horizontal line, width for a vertical column.
        (int lastSize, int nextSize) = last.IsTall ? (last.Width, next.Width) : (last.Height, next.Height);
        if (Math.Max(lastSize, nextSize) > Math.Min(lastSize, nextSize) * tuning.LineSizeRatio)
            return false;
        double gapLimit = Math.Min(lastSize, nextSize) * tuning.LineGap;
        return last.IsTall
            ? Overlaps(last.Y, last.Height, next.Y, next.Height) &&
                last.X - (next.X + next.Width) is var columnGap && columnGap >= -nextSize / 2 && columnGap <= gapLimit
            : Overlaps(last.X, last.Width, next.X, next.Width) &&
                next.Y - (last.Y + last.Height) is var lineGap && lineGap >= -nextSize / 2 && lineGap <= gapLimit;
    }

    private static bool Overlaps(int start, int length, int otherStart, int otherLength) =>
        start < otherStart + otherLength && otherStart < start + length;
}

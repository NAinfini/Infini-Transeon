using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Profiles;

namespace InfiniTranseon.Core.Ocr;

public sealed record LineBreakPolicy
{
    public LineBreakPolicy(
        LineBreakMode mode,
        string? customSeparator = null,
        LineAlignment alignment = LineAlignment.Auto)
    {
        if (mode == LineBreakMode.CustomSeparator && customSeparator is null)
            throw new ArgumentNullException(nameof(customSeparator));
        Mode = mode;
        CustomSeparator = customSeparator;
        Alignment = alignment;
    }

    public LineBreakMode Mode { get; }
    public string? CustomSeparator { get; }
    public LineAlignment Alignment { get; }

    public static LineBreakPolicy FromProfile(ProfileRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        return new LineBreakPolicy(
            region.LineBreakMode,
            region.CustomLineSeparator,
            region.LineAlignment);
    }
}

/// <param name="LineCount">How many captured lines the box holds: more than one for a paragraph
/// whose wrapped lines were joined into one passage.</param>
public sealed record ProcessedOcrLine(
    string OriginalText,
    string NormalizedText,
    NormalizedRect Bounds,
    double Confidence,
    bool IsVertical = false,
    int LineCount = 1);

public sealed record ProcessedOcrText(
    SensitiveSourceText OriginalText,
    string NormalizedText,
    IReadOnlyList<ProcessedOcrLine> Lines,
    IReadOnlyList<string> TranslationSegments,
    string? Speaker,
    TextDiagnosticSummary Diagnostic)
{
    /// <summary>Lines past the overlay's per-region limit, in reading order, left out.</summary>
    public int DroppedLineCount { get; init; }

    /// <summary>Lines of program code, left untranslated as they are on screen.</summary>
    public int CodeLineCount { get; init; }
}

/// <summary>The paragraph grouping values in <c>paragraph-lines.json</c>; see that file for units and meaning.</summary>
internal sealed record ParagraphTuning(double LineGap, double LineSizeRatio, double Alignment, int MinimumLineWidth)
{
    internal static ParagraphTuning Default { get; } = Load();

    private static ParagraphTuning Load()
    {
        Dictionary<string, double> values = OcrTuningData.Read("InfiniTranseon.Core.Ocr.paragraph-lines.json");
        return new ParagraphTuning(
            values["lineGap"], values["lineSizeRatio"], values["alignment"], (int)values["minimumLineWidth"]);
    }
}

public sealed partial class LineLayoutProcessor
{
    public ProcessedOcrText Process(IReadOnlyList<TextLine> sourceLines, LineBreakPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(sourceLines);
        ArgumentNullException.ThrowIfNull(policy);
        string exactSource = string.Join('\n', sourceLines.Select(line => line.Text));
        var sensitive = new SensitiveSourceText(exactSource);
        IReadOnlyList<TextLine> ordered = OrderLines(sourceLines);
        var processed = new List<ProcessedOcrLine>(ordered.Count);
        foreach (TextLine line in ordered)
        {
            string normalized = TextNormalizer.Normalize(line.Text);
            if (!TextNormalizer.ContainsMeaningfulText(normalized)) continue;
            if (processed.Any(existing =>
                string.Equals(existing.NormalizedText, normalized, StringComparison.Ordinal) &&
                IntersectionOverUnion(existing.Bounds, line.Bounds) >= 0.5))
            {
                continue;
            }
            processed.Add(new ProcessedOcrLine(line.Text, normalized, line.Bounds, line.Confidence, line.IsVertical));
        }
        int codeLines = RemoveCode(processed);
        if (policy.Mode != LineBreakMode.KeyValueRows)
            processed = JoinParagraphLines(processed, ParagraphTuning.Default);
        // Every line becomes one entry of the region's overlay slot, which carries at most this many.
        int dropped = Math.Max(0, processed.Count - RuntimeOverlayDesiredStatePayloadCodec.MaxLinesPerSlot);
        if (dropped > 0)
            processed.RemoveRange(RuntimeOverlayDesiredStatePayloadCodec.MaxLinesPerSlot, dropped);

        string? speaker = null;
        if (policy.Mode != LineBreakMode.KeyValueRows && processed.Count > 0 &&
            TrySeparateSpeaker(processed[0].NormalizedText, out string name, out string dialogue))
        {
            speaker = name;
            processed[0] = processed[0] with { NormalizedText = dialogue };
        }

        IReadOnlyList<string> segments = policy.Mode is LineBreakMode.PerBox or LineBreakMode.KeyValueRows
            ? processed.Select(line => line.NormalizedText).Where(text => text.Length > 0).ToArray()
            : processed.Count == 0 ? [] : [Join(processed, policy)];
        string normalizedText = policy.Mode switch
        {
            LineBreakMode.JoinParagraph => JoinParagraph(processed),
            LineBreakMode.CustomSeparator => string.Join(policy.CustomSeparator!, processed.Select(line => line.NormalizedText)),
            _ => string.Join('\n', processed.Select(line => line.NormalizedText)),
        };
        if (policy.Mode is LineBreakMode.PerBox or LineBreakMode.KeyValueRows)
            normalizedText = string.Join('\n', segments);

        return new ProcessedOcrText(
            sensitive,
            normalizedText,
            processed.AsReadOnly(),
            segments,
            speaker,
            new TextDiagnosticSummary(sensitive.Length, sensitive.Sha256))
        {
            DroppedLineCount = dropped,
            CodeLineCount = codeLines,
        };
    }

    /// <summary>
    /// Leaves program code as it is on screen: code lines are neither translated nor drawn over. What
    /// a program printed belongs to its code: a line set close under a code line (no further than
    /// half that line's height: the lines of a code block sit tight, the prose after it a line
    /// apart) is code when it holds no letter, and any line is when it is the one right under an
    /// interactive prompt (<c>&gt;&gt;&gt;</c>).
    /// </summary>
    private static int RemoveCode(List<ProcessedOcrLine> lines)
    {
        var code = lines.Where(line => IsCode(line.NormalizedText)).ToHashSet();
        foreach (ProcessedOcrLine line in lines.OrderBy(line => line.Bounds.Y))
        {
            ProcessedOcrLine? above = lines
                .Where(other => other.Bounds.Y < line.Bounds.Y &&
                    other.Bounds.X < line.Bounds.X + line.Bounds.Width &&
                    line.Bounds.X < other.Bounds.X + other.Bounds.Width)
                .MaxBy(other => other.Bounds.Y);
            if (above is null || !code.Contains(above) ||
                line.Bounds.Y - (above.Bounds.Y + above.Bounds.Height) > above.Bounds.Height / 2)
                continue;
            if (Prompt().IsMatch(above.NormalizedText) || !line.NormalizedText.Any(char.IsLetter))
                code.Add(line);
        }
        // What the reader boxed apart to the right of a prompt line, level with it, is that line's
        // comment, even when the space after its '#' was lost ("#2 to the power of 7"). A '#' with a
        // digit elsewhere stays text ("#1 Fan").
        foreach (ProcessedOcrLine line in lines)
        {
            double middle = line.Bounds.Y + line.Bounds.Height / 2;
            if (lines.Any(prompt => prompt.Bounds.X + prompt.Bounds.Width <= line.Bounds.X &&
                    Math.Abs(prompt.Bounds.Y + prompt.Bounds.Height / 2 - middle) <= prompt.Bounds.Height / 2 &&
                    Prompt().IsMatch(prompt.NormalizedText)))
                code.Add(line);
        }
        return lines.RemoveAll(code.Contains);
    }

    /// <summary>
    /// Joins the wrapped lines of each paragraph into one line over the paragraph's area, so the
    /// paragraph is translated as one passage: translated line by line, a sentence cut at a line end
    /// became two wrong fragments. A line joins the paragraph whose last line it continues (see
    /// <c>paragraph-lines.json</c>); the paragraph keeps the reading position of its earliest line.
    /// Vertical blocks arrive already joined by the reader.
    /// </summary>
    private static List<ProcessedOcrLine> JoinParagraphLines(List<ProcessedOcrLine> lines, ParagraphTuning tuning)
    {
        // Lines are taken top to bottom: the reading order puts a line level with a taller label
        // beside it (a table's header cell) into that label's row, ahead of the line above it.
        var paragraphs = new List<List<ProcessedOcrLine>>();
        foreach (ProcessedOcrLine line in lines.OrderBy(line => line.Bounds.Y))
        {
            List<ProcessedOcrLine>? paragraph = paragraphs.LastOrDefault(candidate => Continues(candidate, line, tuning));
            if (paragraph is null)
                paragraphs.Add([line]);
            else
                paragraph.Add(line);
        }
        return paragraphs.OrderBy(paragraph => paragraph.Min(lines.IndexOf)).Select(paragraph => paragraph.Count == 1 ? paragraph[0] : new ProcessedOcrLine(
            string.Join('\n', paragraph.Select(line => line.OriginalText)),
            paragraph.Skip(1).Aggregate(paragraph[0].NormalizedText, (joined, line) =>
                joined + (NeedsSpace(joined, line.NormalizedText) ? " " : string.Empty) + line.NormalizedText),
            Union(paragraph.Select(line => line.Bounds)),
            paragraph.Average(line => line.Confidence),
            LineCount: paragraph.Count)).ToList();
    }

    private static bool Continues(List<ProcessedOcrLine> paragraph, ProcessedOcrLine below, ParagraphTuning tuning)
    {
        ProcessedOcrLine above = paragraph[^1];
        // A line that starts with a digit or a list marker starts an item of its own (a numbered
        // heading, a bulleted entry, a menu entry behind a chevron).
        if (above.IsVertical || below.IsVertical || below.NormalizedText.Length == 0 ||
            char.IsDigit(below.NormalizedText[0]) || IsListMarker(below.NormalizedText[0]) ||
            EndsSentence(above.NormalizedText))
            return false;
        NormalizedRect a = above.Bounds, b = below.Bounds;
        double smaller = Math.Min(a.Height, b.Height);
        double gap = b.Y - (a.Y + a.Height);
        if (Math.Max(a.Height, b.Height) > smaller * tuning.LineSizeRatio ||
            gap < -smaller / 2 || gap > smaller * tuning.LineGap)
            return false;
        int width = DisplayWidth(above.NormalizedText);
        if (width < tuning.MinimumLineWidth) return false;
        double character = a.Width / width;
        double tolerance = tuning.Alignment * character;
        if (Math.Abs(a.X - b.X) > tolerance && Math.Abs(a.X + a.Width / 2 - (b.X + b.Width / 2)) > tolerance)
            return false;
        // The line above wrapped: the first word of the line below would not have fitted after it
        // within the paragraph's width.
        string next = below.NormalizedText;
        int word = next[0] >= 0x2E80 ? 2 : DisplayWidth(next[..(next.IndexOf(' ') is var space and >= 0 ? space : next.Length)]);
        double paragraphWidth = paragraph.Max(line => line.Bounds.Width);
        bool wrapped = a.Width + (word + 1) * character >= paragraphWidth - tolerance;
        // A line that starts with a capital starts an item of its own (a list entry, a menu label)
        // unless the paragraph above already has two lines, so its width is known, and its last
        // line wrapped: then the capital is a name that happened to start the next line.
        if (char.IsUpper(next[0]))
            return paragraph.Count >= 2 && wrapped;
        // A line above that ends in a comma goes on whatever its length.
        return above.NormalizedText.TrimEnd()[^1] is ',' or '\u3001' or '\uFF0C' or ';' or '\uFF1B' ||
            wrapped && a.Width + (word + 1) * character >= b.Width - tolerance;
    }

    /// <summary>
    /// A line of program code: a prompt, a comment, an assignment or comparison (<c>name = value</c>),
    /// a method call or a line that is one call with code arguments (a menu choice such as
    /// <c>はい(Y)</c> is text), a statement ending in a semicolon (with an operator, or after
    /// <c>return</c>, <c>let</c>, <c>const</c> or <c>var</c>), a Python definition, or a block
    /// opened or closed by a brace.
    /// </summary>
    private static bool IsCode(string text) => Prompt().IsMatch(text) || CodeLine().IsMatch(text);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^\s*(\$ |#\s|//)|(^|\s)[A-Za-z_][\w.\[\]]*\s*[-+*/%|&]?==?\s*\S|\w\.\w+\(|^\s*[A-Za-z_$][\w.$]*\(([^)]*[\d,'""=][^)]*)?\)\s*;?\s*$|" +
        @"^(?=.*[*=(){}\[\]<>+]).*[\w)\]'""]\s*;\s*$|^\s*(return|let|const|var)\s[^;]*;\s*$|^\s*(def|class)\s+\w+.*:\s*$|{\s*$|^\s*}")]
    private static partial System.Text.RegularExpressions.Regex CodeLine();

    [System.Text.RegularExpressions.GeneratedRegex(@"(^|\s)>>>(\s|$)")]
    private static partial System.Text.RegularExpressions.Regex Prompt();

    private static bool IsListMarker(char character) =>
        character is '>' or '\u203A' or '\u00BB' or '\u2022' or '\u00B7' or '\u25AA' or '\u2023' or '\u25E6' or
            '\u25B6' or '\u25B8' or '\u30FB' or '-' or '*' or '\u2013' or '\u2014';

    /// <summary>Width in narrow characters: a character from the CJK range on counts as two.</summary>
    private static int DisplayWidth(string text) => text.Sum(character => character >= 0x2E80 ? 2 : 1);

    private static bool EndsSentence(string text)
    {
        string trimmed = text.TrimEnd().TrimEnd('"', '\'', '”', '’', ')', '）', '」', '』', '】', '》', '〉', ']');
        return trimmed.Length > 0 && trimmed[^1] is '.' or '!' or '?' or '…' or ':' or '。' or '！' or '？' or '．' or '｡' or '：';
    }

    private static IReadOnlyList<TextLine> OrderLines(IReadOnlyList<TextLine> lines)
    {
        var remaining = lines.OrderBy(line => line.Bounds.Y).ThenBy(line => line.Bounds.X).ToList();
        var ordered = new List<TextLine>(remaining.Count);
        while (remaining.Count > 0)
        {
            TextLine first = remaining[0];
            double tolerance = first.Bounds.Height * 0.5;
            List<TextLine> row = remaining.Where(line => Math.Abs(line.Bounds.Y - first.Bounds.Y) <= tolerance)
                .OrderBy(line => line.Bounds.X)
                .ToList();
            ordered.AddRange(row);
            foreach (TextLine item in row) remaining.Remove(item);
        }
        return ordered;
    }

    private static string Join(IReadOnlyList<ProcessedOcrLine> lines, LineBreakPolicy policy) =>
        policy.Mode switch
        {
            LineBreakMode.JoinParagraph => JoinParagraph(lines),
            LineBreakMode.CustomSeparator => string.Join(policy.CustomSeparator!, lines.Select(line => line.NormalizedText)),
            _ => string.Join('\n', lines.Select(line => line.NormalizedText)),
        };

    private static string JoinParagraph(IReadOnlyList<ProcessedOcrLine> lines)
    {
        if (lines.Count == 0) return string.Empty;
        var result = new System.Text.StringBuilder(lines[0].NormalizedText);
        for (int index = 1; index < lines.Count; index++)
        {
            ProcessedOcrLine previous = lines[index - 1];
            ProcessedOcrLine current = lines[index];
            double gap = current.Bounds.Y - (previous.Bounds.Y + previous.Bounds.Height);
            if (gap > Math.Max(previous.Bounds.Height, current.Bounds.Height) * 1.8)
                result.Append("\n\n");
            else if (NeedsSpace(previous.NormalizedText, current.NormalizedText))
                result.Append(' ');
            result.Append(current.NormalizedText);
        }
        return result.ToString();
    }

    /// <summary>
    /// Whether two wrapped lines of one sentence join with a space. Scripts written with spaces
    /// between words need one at every wrap, after punctuation too ("coins," + "and"); CJK text
    /// (from U+2E80 on, its punctuation included) is written without them.
    /// </summary>
    internal static bool NeedsSpace(string left, string right) =>
        left.Length > 0 && right.Length > 0 &&
        left[^1] < 0x2E80 && right[0] < 0x2E80 && left[^1] != '-' &&
        !char.IsWhiteSpace(left[^1]) && !char.IsWhiteSpace(right[0]);

    private static bool TrySeparateSpeaker(string text, out string speaker, out string dialogue)
    {
        int colon = text.IndexOfAny([':', '：']);
        if (colon is <= 0 or > 32)
        {
            speaker = string.Empty;
            dialogue = text;
            return false;
        }
        string candidate = text[..colon].Trim();
        if (candidate.Any(char.IsDigit) || !candidate.Any(char.IsLetter))
        {
            speaker = string.Empty;
            dialogue = text;
            return false;
        }
        speaker = candidate;
        dialogue = text[(colon + 1)..].TrimStart();
        return dialogue.Any(char.IsLetter);
    }

    private static NormalizedRect Union(IEnumerable<NormalizedRect> values)
    {
        NormalizedRect[] rectangles = values.ToArray();
        double left = rectangles.Min(item => item.X), top = rectangles.Min(item => item.Y);
        return new NormalizedRect(left, top,
            rectangles.Max(item => item.X + item.Width) - left, rectangles.Max(item => item.Y + item.Height) - top);
    }

    private static double IntersectionOverUnion(NormalizedRect left, NormalizedRect right)
    {
        double x = Math.Max(left.X, right.X);
        double y = Math.Max(left.Y, right.Y);
        double edgeX = Math.Min(left.X + left.Width, right.X + right.Width);
        double edgeY = Math.Min(left.Y + left.Height, right.Y + right.Height);
        double intersection = Math.Max(0, edgeX - x) * Math.Max(0, edgeY - y);
        double union = left.Width * left.Height + right.Width * right.Height - intersection;
        return union > 0 ? intersection / union : 0;
    }
}

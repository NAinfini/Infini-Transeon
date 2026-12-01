using System.Text.RegularExpressions;

namespace InfiniTranseon.Core.Translation;

public enum GlossarySuggestionKind
{
    /// <summary>A speaker label: "Name: line", "Name「line」" or "【Name】".</summary>
    Speaker,

    /// <summary>A katakana run, the usual spelling of foreign and invented names in Japanese.</summary>
    Katakana,

    /// <summary>A capitalized word or phrase that also appears mid-sentence.</summary>
    CapitalizedName,
}

public sealed record DetectedGlossaryTerm(string Source, GlossarySuggestionKind Kind, int Occurrences);

/// <summary>
/// Finds proper names that recur across recent source lines, as candidates for the glossary.
/// It only proposes: a term counts once per line and must recur in at least
/// <c>minimumOccurrences</c> lines.
/// </summary>
public static partial class GlossaryNameDetector
{
    public static IReadOnlyList<DetectedGlossaryTerm> Detect(
        IEnumerable<string> sourceLines,
        int minimumOccurrences = 2)
    {
        ArgumentNullException.ThrowIfNull(sourceLines);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumOccurrences, 1);
        var counts = new Dictionary<string, (GlossarySuggestionKind Kind, int Lines)>(StringComparer.Ordinal);
        foreach (string text in sourceLines)
        {
            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var found = new Dictionary<string, GlossarySuggestionKind>(StringComparer.Ordinal);
                Match speaker = SpeakerLabel().Match(line);
                if (speaker.Success) found.TryAdd(speaker.Groups["name"].Value, GlossarySuggestionKind.Speaker);
                foreach (Match match in Katakana().Matches(line))
                {
                    string run = match.Value.Trim('・');
                    if (run.Length >= 3 && run.Any(character => character != 'ー'))
                        found.TryAdd(run, GlossarySuggestionKind.Katakana);
                }
                foreach (Match match in Capitalized().Matches(line))
                {
                    // Every sentence starts with a capital; only a capital inside one marks a name,
                    // so a phrase that opens a sentence keeps only the words after its first.
                    string before = line[..match.Index].TrimEnd();
                    string name = before.Length > 0 && before[^1] is not ('.' or '!' or '?' or '"' or '“' or ':')
                        ? match.Value
                        : match.Value.IndexOf(' ') is int space and > 0 ? match.Value[(space + 1)..].TrimStart() : string.Empty;
                    if (name.Length > 0) found.TryAdd(name, GlossarySuggestionKind.CapitalizedName);
                }
                foreach ((string term, GlossarySuggestionKind kind) in found)
                {
                    counts[term] = counts.TryGetValue(term, out var current)
                        ? (current.Kind == GlossarySuggestionKind.Speaker ? current.Kind : kind, current.Lines + 1)
                        : (kind, 1);
                }
            }
        }
        return counts
            .Where(item => item.Value.Lines >= minimumOccurrences)
            .OrderByDescending(item => item.Value.Lines)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new DetectedGlossaryTerm(item.Key, item.Value.Kind, item.Value.Lines))
            .ToArray();
    }

    // "Name: …" (not "HP: 100"), "Name「…」", "Name『…』" or "【Name】…".
    [GeneratedRegex(@"^(?:【(?<name>[^】\s]{1,24})】|(?<name>[^\s:：「」『』【】()（）]{1,24})\s*(?:[:：](?!\s*\d)|(?=[「『])))")]
    private static partial Regex SpeakerLabel();

    [GeneratedRegex(@"[ァ-ヺー・]{3,}")]
    private static partial Regex Katakana();

    [GeneratedRegex(@"\b[A-Z][a-z]{2,}(?:\s+[A-Z][a-z]{2,})*\b")]
    private static partial Regex Capitalized();
}

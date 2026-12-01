using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Profiles;

/// <summary>One glossary entry exactly as the profile document stores it.</summary>
public sealed record ProfileGlossaryEntry(
    string Source,
    string Target,
    string Scope,
    bool CaseSensitive,
    bool Protected,
    string Notes);

public enum GlossarySuggestionStatus
{
    Pending,

    /// <summary>Kept so the same term is not proposed again.</summary>
    Rejected,
}

public sealed record GlossarySuggestion(
    string Source,
    GlossarySuggestionKind Kind,
    int Occurrences,
    GlossarySuggestionStatus Status);

/// <summary>
/// The profile glossary and its suggestions, kept in the profile document's extension data
/// ("glossary" and "glossarySuggestions"). A suggestion never reaches translation until it is
/// accepted into the glossary with a target term.
/// </summary>
public static class ProfileGlossary
{
    private const string GlossaryKey = "glossary";
    private const string SuggestionsKey = "glossarySuggestions";
    private static readonly JsonSerializerOptions SuggestionJson = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static IReadOnlyList<ProfileGlossaryEntry> Read(ProfileDocument document) =>
        ReadArray<ProfileGlossaryEntry>(document, GlossaryKey, options: null);

    public static ProfileDocument With(ProfileDocument document, IReadOnlyList<ProfileGlossaryEntry> entries) =>
        WithArray(document, GlossaryKey, entries, options: null);

    public static IReadOnlyList<GlossarySuggestion> ReadSuggestions(ProfileDocument document) =>
        ReadArray<GlossarySuggestion>(document, SuggestionsKey, SuggestionJson);

    /// <summary>
    /// Adds detected terms that are neither in the glossary nor already suggested or rejected;
    /// a pending suggestion that recurs again only updates its count.
    /// </summary>
    public static ProfileDocument MergeSuggestions(
        ProfileDocument document,
        IEnumerable<DetectedGlossaryTerm> detected)
    {
        ArgumentNullException.ThrowIfNull(detected);
        HashSet<string> glossary = Read(document).Select(entry => entry.Source).ToHashSet(StringComparer.Ordinal);
        var suggestions = ReadSuggestions(document).ToDictionary(item => item.Source, StringComparer.Ordinal);
        foreach (DetectedGlossaryTerm term in detected)
        {
            if (glossary.Contains(term.Source)) continue;
            if (!suggestions.TryGetValue(term.Source, out GlossarySuggestion? current))
                suggestions[term.Source] = new GlossarySuggestion(
                    term.Source, term.Kind, term.Occurrences, GlossarySuggestionStatus.Pending);
            else if (current.Status == GlossarySuggestionStatus.Pending && term.Occurrences > current.Occurrences)
                suggestions[term.Source] = current with { Occurrences = term.Occurrences };
        }
        return WithArray(document, SuggestionsKey, suggestions.Values.ToArray(), SuggestionJson);
    }

    /// <summary>
    /// Moves the suggestion for <paramref name="entry"/>'s source into the glossary as that entry,
    /// carrying the target term and options the user chose.
    /// </summary>
    public static ProfileDocument Accept(ProfileDocument document, ProfileGlossaryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Target);
        GlossarySuggestion[] remaining = RequireSuggestion(document, entry.Source);
        ProfileGlossaryEntry[] entries =
        [
            .. Read(document).Where(existing => !string.Equals(existing.Source, entry.Source, StringComparison.Ordinal)),
            entry,
        ];
        return WithArray(With(document, entries), SuggestionsKey, remaining, SuggestionJson);
    }

    public static ProfileDocument Reject(ProfileDocument document, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        GlossarySuggestion[] remaining = RequireSuggestion(document, source);
        GlossarySuggestion suggestion = ReadSuggestions(document).First(item =>
            string.Equals(item.Source, source, StringComparison.Ordinal));
        return WithArray(document, SuggestionsKey,
            [.. remaining, suggestion with { Status = GlossarySuggestionStatus.Rejected }],
            SuggestionJson);
    }

    private static GlossarySuggestion[] RequireSuggestion(ProfileDocument document, string source)
    {
        IReadOnlyList<GlossarySuggestion> suggestions = ReadSuggestions(document);
        if (!suggestions.Any(item => string.Equals(item.Source, source, StringComparison.Ordinal)))
            throw new KeyNotFoundException("glossary.suggestion.notFound");
        return suggestions.Where(item => !string.Equals(item.Source, source, StringComparison.Ordinal)).ToArray();
    }

    private static IReadOnlyList<T> ReadArray<T>(
        ProfileDocument document, string key, JsonSerializerOptions? options)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.ExtensionData.TryGetValue(key, out JsonElement element) &&
            element.ValueKind == JsonValueKind.Array
                ? element.Deserialize<T[]>(options) ?? []
                : [];
    }

    private static ProfileDocument WithArray<T>(
        ProfileDocument document, string key, IReadOnlyList<T> values, JsonSerializerOptions? options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(values);
        var extension = new Dictionary<string, JsonElement>(document.ExtensionData, StringComparer.Ordinal)
        {
            [key] = JsonSerializer.SerializeToElement(values, options),
        };
        return document with { ExtensionData = extension };
    }
}

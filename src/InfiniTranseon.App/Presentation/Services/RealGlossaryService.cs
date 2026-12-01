using System.Text.Json;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Storage;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// The profile glossary and its pending name suggestions. Both live in the profile document
/// (<see cref="ProfileGlossary"/>); every change is saved through the <see cref="ProfileRepository"/>
/// and re-applied to a running runtime so the next translation already uses it. The style prompt
/// versions AI translators follow live in the same document and are edited here too.
/// </summary>
public sealed class RealGlossaryService : IGlossaryService
{
    private readonly ProfileRepository _repository;
    private readonly GlossarySuggestionService _suggestions;
    private readonly IRuntimeControlService _runtime;

    public RealGlossaryService(ProfileRepository repository, IRuntimeControlService runtime)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(runtime);
        _repository = repository;
        _suggestions = new GlossarySuggestionService(repository);
        _runtime = runtime;
    }

    public async Task<GlossaryState> GetAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        StateOf(await LoadAsync(profileId, cancellationToken).ConfigureAwait(false));

    public async Task<GlossaryState> UpsertAsync(
        Guid profileId,
        ProfileGlossaryEntry entry,
        string? replacingSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Target);
        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        string removeKey = string.IsNullOrWhiteSpace(replacingSource) ? entry.Source : replacingSource;
        ProfileGlossaryEntry[] entries =
        [
            .. ProfileGlossary.Read(profile).Where(existing =>
                !string.Equals(existing.Source, removeKey, StringComparison.Ordinal) &&
                !string.Equals(existing.Source, entry.Source, StringComparison.Ordinal)),
            entry,
        ];
        return await SaveAsync(ProfileGlossary.With(profile, entries), cancellationToken).ConfigureAwait(false);
    }

    public async Task<GlossaryState> RemoveAsync(
        Guid profileId,
        string source,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        ProfileGlossaryEntry[] entries =
        [
            .. ProfileGlossary.Read(profile).Where(existing =>
                !string.Equals(existing.Source, source, StringComparison.Ordinal)),
        ];
        return await SaveAsync(ProfileGlossary.With(profile, entries), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Proposes recurring names from what the running profile translated this session. With the
    /// profile not running there is no recent text, so only the already pending suggestions return.
    /// </summary>
    public async Task<GlossaryState> SuggestAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> recent =
            await _runtime.GetRecentSourceTextAsync(profileId, cancellationToken).ConfigureAwait(false);
        await _suggestions.SuggestAsync(profileId, recent, cancellationToken).ConfigureAwait(false);
        return await GetAsync(profileId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GlossaryState> AcceptSuggestionAsync(
        Guid profileId,
        ProfileGlossaryEntry entry,
        CancellationToken cancellationToken = default)
    {
        ProfileDocument updated =
            await _suggestions.AcceptAsync(profileId, entry, cancellationToken).ConfigureAwait(false);
        await _runtime.ApplyProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
        return StateOf(updated);
    }

    public async Task<GlossaryState> RejectSuggestionAsync(
        Guid profileId,
        string source,
        CancellationToken cancellationToken = default)
    {
        ProfileDocument updated =
            await _suggestions.RejectAsync(profileId, source, cancellationToken).ConfigureAwait(false);
        return StateOf(updated);
    }

    public async Task<GlossaryState> ImportAsync(
        Guid profileId,
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.CanSeek && source.Length > MaximumTransferBytes)
            throw new InvalidDataException("glossary.import.tooLarge");
        GlossaryTransferDocument document;
        try
        {
            document = await JsonSerializer.DeserializeAsync<GlossaryTransferDocument>(
                    source,
                    cancellationToken: cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("glossary.import.invalid");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("glossary.import.invalid");
        }
        if (document.SchemaVersion != 1 || document.Entries is null || document.Entries.Count > 10_000 ||
            document.Entries.Any(entry =>
                string.IsNullOrWhiteSpace(entry.SourceTerm) ||
                string.IsNullOrWhiteSpace(entry.TargetTerm) ||
                entry.SourceTerm.Length > 1024 ||
                entry.TargetTerm.Length > 4096 ||
                (entry.Notes?.Length ?? 0) > 4096))
            throw new InvalidDataException("glossary.import.invalid");

        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        var entries = ProfileGlossary.Read(profile).ToDictionary(entry => entry.Source, StringComparer.Ordinal);
        foreach (GlossaryTransferEntry entry in document.Entries)
        {
            entries[entry.SourceTerm] = new ProfileGlossaryEntry(
                entry.SourceTerm,
                entry.TargetTerm,
                string.IsNullOrWhiteSpace(entry.Scope) ? "profile" : entry.Scope,
                entry.CaseSensitive,
                entry.Protected,
                entry.Notes ?? string.Empty);
        }
        return await SaveAsync(
            ProfileGlossary.With(profile, [.. entries.Values.OrderBy(entry => entry.Source, StringComparer.Ordinal)]),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ExportAsync(Guid profileId, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(
            destination,
            new GlossaryTransferDocument(
                1,
                [.. ProfileGlossary.Read(profile).Select(entry => new GlossaryTransferEntry(
                    entry.Source,
                    entry.Target,
                    entry.Scope,
                    entry.CaseSensitive,
                    entry.Protected,
                    entry.Notes))]),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<GlossaryState> SaveStylePromptAsync(
        Guid profileId,
        string name,
        string template,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(template))
            throw new ArgumentException("stylePrompt.required");
        if (name.Length > 128 || template.Length > 8_192)
            throw new InvalidDataException("stylePrompt.tooLong");
        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        if (profile.StylePrompt.Versions.Count >= 32)
            throw new InvalidOperationException("stylePrompt.tooMany");
        int version = profile.StylePrompt.Versions.Count == 0
            ? 1
            : checked(profile.StylePrompt.Versions.Max(item => item.Version) + 1);
        List<ProfileStylePromptVersion> versions =
        [
            .. profile.StylePrompt.Versions,
            new ProfileStylePromptVersion
            {
                Version = version,
                Name = name.Trim(),
                Template = template.Trim(),
                CreatedAt = DateTimeOffset.UtcNow,
            },
        ];
        return await SaveAsync(
            profile with { StylePrompt = new ProfileStylePromptSettings { ActiveVersion = version, Versions = versions } },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GlossaryState> ActivateStylePromptAsync(
        Guid profileId,
        int version,
        CancellationToken cancellationToken = default)
    {
        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        if (!profile.StylePrompt.Versions.Any(item => item.Version == version))
            throw new KeyNotFoundException("stylePrompt.notFound");
        return await SaveAsync(
            profile with { StylePrompt = profile.StylePrompt with { ActiveVersion = version } },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<GlossaryState> SaveAsync(ProfileDocument document, CancellationToken cancellationToken)
    {
        await _repository.SaveAsync(document, cancellationToken).ConfigureAwait(false);
        await _runtime.ApplyProfileAsync(document.ProfileId, cancellationToken).ConfigureAwait(false);
        return StateOf(document);
    }

    private async Task<ProfileDocument> LoadAsync(Guid profileId, CancellationToken cancellationToken) =>
        await _repository.LoadAsync(profileId, cancellationToken).ConfigureAwait(false) ??
        throw new KeyNotFoundException("profile.notFound");

    private static GlossaryState StateOf(ProfileDocument profile) => new(
        ProfileGlossary.Read(profile),
        [.. ProfileGlossary.ReadSuggestions(profile)
            .Where(item => item.Status == GlossarySuggestionStatus.Pending)
            .OrderByDescending(item => item.Occurrences)],
        [.. profile.StylePrompt.Versions.OrderByDescending(version => version.Version)],
        profile.StylePrompt.ActiveVersion);

    private const long MaximumTransferBytes = 5 * 1024 * 1024;

    // The .itrglossary file earlier versions wrote: PascalCase names, schema version 1.
    private sealed record GlossaryTransferDocument(int SchemaVersion, IReadOnlyList<GlossaryTransferEntry> Entries);

    private sealed record GlossaryTransferEntry(
        string SourceTerm,
        string TargetTerm,
        string Scope,
        bool CaseSensitive,
        bool Protected,
        string? Notes);
}

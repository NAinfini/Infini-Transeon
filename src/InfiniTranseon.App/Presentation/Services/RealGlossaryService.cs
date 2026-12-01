using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Storage;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// The profile glossary and its pending name suggestions. Both live in the profile document
/// (<see cref="ProfileGlossary"/>); every change is saved through the <see cref="ProfileRepository"/>
/// and re-applied to a running runtime so the next translation already uses it.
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
            .OrderByDescending(item => item.Occurrences)]);
}

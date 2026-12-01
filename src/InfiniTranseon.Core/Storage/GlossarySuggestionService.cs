using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Storage;

/// <summary>
/// Turns recurring names in recent source text into pending glossary suggestions on the profile,
/// and accepts or rejects them. Accepting changes the glossary, so the caller re-applies the
/// returned profile to a running runtime exactly as after any other glossary edit.
/// </summary>
public sealed class GlossarySuggestionService
{
    private readonly ProfileRepository _repository;

    public GlossarySuggestionService(ProfileRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    /// <summary>Records new suggestions from <paramref name="recentSourceText"/>; returns every pending one.</summary>
    public async Task<IReadOnlyList<GlossarySuggestion>> SuggestAsync(
        Guid profileId,
        IEnumerable<string> recentSourceText,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recentSourceText);
        ProfileDocument profile = await LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        ProfileDocument updated = ProfileGlossary.MergeSuggestions(
            profile, GlossaryNameDetector.Detect(recentSourceText));
        IReadOnlyList<GlossarySuggestion> suggestions = ProfileGlossary.ReadSuggestions(updated);
        if (!suggestions.SequenceEqual(ProfileGlossary.ReadSuggestions(profile)))
            await _repository.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        return suggestions.Where(item => item.Status == GlossarySuggestionStatus.Pending).ToArray();
    }

    public async Task<ProfileDocument> AcceptAsync(
        Guid profileId,
        ProfileGlossaryEntry entry,
        CancellationToken cancellationToken = default)
    {
        ProfileDocument updated = ProfileGlossary.Accept(
            await LoadAsync(profileId, cancellationToken).ConfigureAwait(false), entry);
        await _repository.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<ProfileDocument> RejectAsync(
        Guid profileId,
        string source,
        CancellationToken cancellationToken = default)
    {
        ProfileDocument updated = ProfileGlossary.Reject(
            await LoadAsync(profileId, cancellationToken).ConfigureAwait(false), source);
        await _repository.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private async Task<ProfileDocument> LoadAsync(Guid profileId, CancellationToken cancellationToken) =>
        await _repository.LoadAsync(profileId, cancellationToken).ConfigureAwait(false) ??
            throw new KeyNotFoundException("profile.notFound");
}

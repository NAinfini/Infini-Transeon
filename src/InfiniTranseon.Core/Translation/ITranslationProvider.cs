using InfiniTranseon.Contracts.Translation;

namespace InfiniTranseon.Core.Translation;

public interface ITranslationProvider
{
    /// <summary>Whether the adapter sends <see cref="TranslationRequest.Image"/> to its model.</summary>
    bool SupportsImageInput => false;

    IAsyncEnumerable<ProviderWireEvent> StreamAsync(
        TranslationRequest request,
        CancellationToken cancellationToken);
}

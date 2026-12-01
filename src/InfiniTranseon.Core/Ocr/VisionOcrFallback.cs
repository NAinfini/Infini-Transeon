using System.Collections.Concurrent;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Ocr;

/// <summary>What one OCR source area may do when its OCR reads nothing or reads poorly.</summary>
/// <param name="OcrSkipped">
/// The crop reached managed code only because the native Windows recognizer read nothing from
/// it, so there is no primary result to keep and the vision model always reads it.
/// </param>
public sealed record VisionOcrFallbackPolicy(
    string ProviderId,
    double MinimumConfidence,
    string SourceLanguage,
    string TargetLanguage,
    bool StrictOffline,
    bool OcrSkipped = false)
{
    /// <summary>
    /// The fallback policy of every enabled region of a profile, keyed by the OCR source area
    /// the native scheduler stamps on each crop; null when no region of the profile enables it.
    /// </summary>
    public static Func<SourceGenerationToken, VisionOcrFallbackPolicy?>? FromProfile(
        ProfileDocument profile,
        Func<string, RuntimeOcrBackend> ocrBackendResolver)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(ocrBackendResolver);
        ProfileRegion[] regions = profile.Targets
            .SelectMany(target => target.RemainingAreaRegion is null
                ? target.Regions
                : target.Regions.Append(target.RemainingAreaRegion))
            .Where(region => region.Ocr.VisionFallbackEnabled)
            .ToArray();
        if (regions.Length == 0) return null;
        return source =>
        {
            ProfileRegion? region = regions.FirstOrDefault(candidate =>
                candidate.AreaMode == source.Area.Kind &&
                (source.Area.Kind != CaptureAreaKind.UserRegion ||
                    candidate.RegionId == source.Area.UserRegionId?.Value));
            return region is null ? null : new VisionOcrFallbackPolicy(
                region.Ocr.VisionFallbackProviderId,
                region.Ocr.VisionFallbackMinimumConfidence,
                profile.SourceLanguage,
                profile.TargetLanguage,
                profile.StrictOffline,
                !region.Ocr.UseCloudOcr &&
                    ocrBackendResolver(region.Ocr.RecognitionLanguage) == RuntimeOcrBackend.Windows);
        };
    }
}

/// <summary>
/// Reads a crop with a vision-capable model when the OCR found no text or only low-confidence
/// text. The model's transcription replaces the OCR lines and then flows through the normal
/// translation channels, so glossary, context, memory and corrections apply exactly as they do
/// to OCR text. A failed or empty reading keeps the OCR result and is reported once per code.
/// </summary>
public sealed class VisionOcrFallback
{
    private readonly OnlineProviderService _providers;
    private readonly Func<SourceGenerationToken, VisionOcrFallbackPolicy?> _policy;
    private readonly Action<string> _report;
    private readonly ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout;

    public VisionOcrFallback(
        OnlineProviderService providers,
        Func<SourceGenerationToken, VisionOcrFallbackPolicy?> policy,
        Action<string> report,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(report);
        _providers = providers;
        _policy = policy;
        _report = report;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public bool ReadsEveryCrop(SourceGenerationToken source) =>
        _policy(source)?.OcrSkipped == true;

    public static bool NeedsFallback(OcrResultSnapshot result, double minimumConfidence) =>
        result.TerminalErrorCode is not null ||
        result.Lines.Count == 0 ||
        result.Lines.Average(line => line.Confidence) < minimumConfidence;

    public async ValueTask<OcrResultSnapshot> ApplyAsync(
        OcrResultSnapshot primary,
        string mimeType,
        ReadOnlyMemory<byte> encodedCrop,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(primary);
        SourceGenerationToken source = primary.ExecutionToken.Source;
        VisionOcrFallbackPolicy? policy = _policy(source);
        if (policy is null || !policy.OcrSkipped && !NeedsFallback(primary, policy.MinimumConfidence))
            return primary;

        var channel = new ChannelExecutionToken(
            source, new TranslationChannelId(Guid.NewGuid()), Guid.NewGuid(), Guid.NewGuid());
        var request = new TranslationRequest(
            string.Empty,
            policy.SourceLanguage,
            policy.TargetLanguage,
            new TranslationContext(null, null, null, null, [], []),
            [],
            new StageExecutionToken(channel, Guid.NewGuid(), 1, 1, 1),
            _timeout,
            Guid.NewGuid().ToString("n"),
            MaximumOutputCharacters: RuntimeCapabilities.VersionOne.MaxSourceChars,
            MaximumOutputTokens: 2_048,
            new ProviderCostReservation("tokens", 8_192, null, null),
            policy.StrictOffline,
            TranslationOperation.Transcribe)
        {
            Image = new TranslationImage(mimeType, encodedCrop),
        };

        string? text = null;
        string? failure = null;
        await foreach (ProviderEvent providerEvent in _providers.StreamAsync(
                           policy.ProviderId, request, cancellationToken).ConfigureAwait(false))
        {
            if (providerEvent is ProviderCompleted completed) text = completed.FinalText;
            else if (providerEvent is ProviderFailed failed) failure = failed.ErrorCode;
            else if (providerEvent is ProviderCancelled cancelled) failure = cancelled.ReasonCode;
        }
        cancellationToken.ThrowIfCancellationRequested();
        string[] lines = (text ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(RuntimeCapabilities.VersionOne.MaxOcrBoxesPerResult)
            .ToArray();
        if (lines.Length == 0)
        {
            // An empty reading is an ordinary "no text" answer; only real failures are reported.
            if (failure is not null and not "provider.emptyOutput" && _reported.TryAdd(failure, 0))
                _report(failure);
            return primary;
        }
        // The model reads text, not geometry: stack its lines evenly over the crop in reading order.
        double height = 1.0 / lines.Length;
        return new OcrResultSnapshot(
            primary.ExecutionToken,
            lines.Select((line, index) => new TextLine(
                line, new NormalizedRect(0, index * height, 1, height), 1)).ToArray(),
            $"vision:{policy.ProviderId}",
            "1",
            true,
            null);
    }
}

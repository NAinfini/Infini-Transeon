using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Settings;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// Routes each recognition to the Windows recognizer or to the downloaded PP-OCR models.
///
/// <see cref="AppOcrBackend.Automatic"/> reads with the accurate tier (PaddleOCR-VL on the GPU)
/// wherever it can run, see <see cref="OcrRuntimeBackendResolver.Route"/>. Otherwise Windows reads
/// the languages whose recognizer pack this machine holds — those packs are Features on Demand that
/// an unpackaged application cannot install, so a Japanese game on an English Windows has no Windows
/// path at all — and the balanced local models read the rest.
///
/// The routing decision is made per call rather than cached, because both sides change underneath
/// it: the user can add a Windows language pack, and an explicitly approved local-model install can
/// complete while the app is open.
/// </summary>
public sealed class SelectingOcrProbe(
    IOcrProbe windows,
    IOcrProbe local,
    IOcrLanguageAvailability availability,
    Func<AppOcrBackend> backend,
    Func<string, string?> accurateProblem) : IOcrProbe
{
    private readonly Func<string, string?> _accurateProblem =
        accurateProblem ?? throw new ArgumentNullException(nameof(accurateProblem));

    private readonly IOcrProbe _windows = windows ?? throw new ArgumentNullException(nameof(windows));
    private readonly IOcrProbe _local = local ?? throw new ArgumentNullException(nameof(local));

    private readonly IOcrLanguageAvailability _availability =
        availability ?? throw new ArgumentNullException(nameof(availability));

    private readonly Func<AppOcrBackend> _backend = backend ?? throw new ArgumentNullException(nameof(backend));

    public ValueTask<OcrProbeResult> RecognizeAsync(
        OcrProbeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Select(request.LanguageTag).RecognizeAsync(request, cancellationToken);
    }

    internal IOcrProbe Select(string? languageTag)
    {
        return OcrRuntimeBackendResolver.Route(
                OcrRuntimeBackendResolver.ToPreference(_backend()), _availability, languageTag, _accurateProblem)
            .Backend switch
        {
            RuntimeOcrBackend.Windows => _windows,
            RuntimeOcrBackend.Local => _local,
            _ => throw new InvalidOperationException("Global OCR preference cannot select cloud OCR."),
        };
    }
}

public static class OcrRuntimeBackendResolver
{
    public static OcrBackendPreference ToPreference(AppOcrBackend backend) => backend switch
    {
        AppOcrBackend.Windows => OcrBackendPreference.Windows,
        AppOcrBackend.Local => OcrBackendPreference.Local,
        AppOcrBackend.LocalAccurate => OcrBackendPreference.LocalAccurate,
        _ => OcrBackendPreference.Automatic,
    };

    /// <summary>
    /// What a preference reads a language with: the Windows recognizer, or the local models at a
    /// tier. This one rule is what step 3 shows (ocr.plan) and what the runtime runs.
    ///
    /// Automatic reads with the accurate tier (PaddleOCR-VL on the GPU) wherever a PP-OCR package
    /// set covers the language and <paramref name="accurateProblem"/> finds nothing in the way; it
    /// names why not (packages missing, no usable GPU), and then Windows reads the languages it can
    /// and the balanced tier the rest. ocr.plan passes a check that finds nothing, so it shows the
    /// tier automatic aims for and offers its download.
    /// </summary>
    public static OcrRoute Route(
        OcrBackendPreference preference,
        IOcrLanguageAvailability availability,
        string? languageTag,
        Func<string, string?> accurateProblem)
    {
        ArgumentNullException.ThrowIfNull(availability);
        ArgumentNullException.ThrowIfNull(accurateProblem);
        if (!Enum.IsDefined(preference))
            throw new ArgumentOutOfRangeException(nameof(preference));
        if (string.IsNullOrWhiteSpace(languageTag) ||
            string.Equals(languageTag, "auto", StringComparison.OrdinalIgnoreCase))
            return new(RuntimeOcrBackend.Windows, PaddleOcrTier.Balanced, null);
        switch (preference)
        {
            case OcrBackendPreference.Windows:
                return new(RuntimeOcrBackend.Windows, PaddleOcrTier.Balanced, null);
            case OcrBackendPreference.Local:
                return new(RuntimeOcrBackend.Local, PaddleOcrTier.Balanced, null);
            case OcrBackendPreference.LocalAccurate:
                return new(RuntimeOcrBackend.Local, PaddleOcrTier.Accurate, null);
        }
        // A language no PP-OCR recognizer covers is never read with the accurate tier: no problem to report.
        string? problem = null;
        if (ManagedPaddleOcrModelCatalog.PackageIdsFor(PaddleOcrTier.Accurate, languageTag) is not null &&
            (problem = accurateProblem(languageTag)) is null)
            return new(RuntimeOcrBackend.Local, PaddleOcrTier.Accurate, null);
        return availability.StatusFor(languageTag).Source == OcrLanguageSource.WindowsRecognizer
            ? new(RuntimeOcrBackend.Windows, PaddleOcrTier.Balanced, problem)
            : new(RuntimeOcrBackend.Local, PaddleOcrTier.Balanced, problem);
    }

    /// <summary>
    /// Why the accurate tier cannot read a language on this machine, or null when it can: its
    /// packages (detector, recognizer, vision model) are not all installed and intact, or there is
    /// no GPU for the vision model.
    /// </summary>
    public static Func<string, string?> AccurateProblem(IPaddleOcrModelCatalog? catalog, Func<bool> hasGpu)
    {
        ArgumentNullException.ThrowIfNull(hasGpu);
        return language => catalog is null || !catalog.TryResolve(language, PaddleOcrTier.Accurate, out _)
            ? PaddleOcrUnavailableException.LanguageNotInstalledCode
            : hasGpu() ? null : PaddleOcrUnavailableException.VisionNoGpuCode;
    }
}

/// <summary>
/// Where a language is read: <paramref name="Tier"/> applies to <see cref="RuntimeOcrBackend.Local"/>.
/// <paramref name="AccurateProblem"/> is why automatic did not take the accurate tier, if it wanted to.
/// </summary>
public readonly record struct OcrRoute(RuntimeOcrBackend Backend, PaddleOcrTier Tier, string? AccurateProblem);

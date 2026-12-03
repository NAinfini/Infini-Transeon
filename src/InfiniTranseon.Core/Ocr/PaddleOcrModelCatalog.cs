using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using InfiniTranseon.Core.Translation.Local;

namespace InfiniTranseon.Core.Ocr;

/// <summary>
/// The local recognition tiers. Both find text with PP-OCRv6 small detection on the CPU.
/// </summary>
public enum PaddleOcrTier
{
    /// <summary>PP-OCRv6 small recognition on the CPU.</summary>
    Balanced,

    /// <summary>
    /// PaddleOCR-VL 1.6 reads each detected block on the GPU; without a usable GPU the PP-OCRv6
    /// small recognizer reads instead.
    /// </summary>
    Accurate,
}

/// <summary>
/// The models one reading needs: each path is a package's <c>inference.onnx</c>, with the
/// package's <c>inference.yml</c> (thresholds, input shape, character dictionary) beside it. The
/// vision package directory is set for the accurate tier only; the model worker loads it.
/// </summary>
public sealed record PaddleOcrModelSet(
    string LanguageTag,
    string DetectionModelPath,
    string RecognitionModelPath,
    string? VisionPackageDirectory = null);

public interface IPaddleOcrModelCatalog
{
    /// <summary>Normalized tags (<c>ja</c>, <c>zh-hans</c>, <c>ko</c>) some installed tier can read offline.</summary>
    IReadOnlyList<string> InstalledLanguageTags { get; }

    bool TryResolve(
        string? languageTag,
        PaddleOcrTier tier,
        [NotNullWhen(true)] out PaddleOcrModelSet? modelSet);
}

/// <summary>
/// Finds installed PP-OCR packages inside the managed model root that
/// <see cref="Translation.Local.ModelPackageService"/> owns, which lays packages out as
/// <c>packages/{modelId}/{version}/{relativePath}</c>. Every package is one upstream ONNX export:
/// <c>inference.onnx</c> and <c>inference.yml</c> in the package root.
///
/// Every tier detects with <c>ppocr-v6-small-det</c> and has a CPU recognizer. PP-OCRv6 reads
/// Chinese, English, Japanese and the Latin-script languages with one recognizer,
/// <c>ppocr-v6-small-rec</c>; a language it does not cover uses its own recognizer from an earlier
/// generation when the catalog has one (Korean: PP-OCRv5 <c>ppocr-v5-rec-ko</c>). The accurate tier
/// adds the PaddleOCR-VL package (<c>paddleocr-vl-1.6</c>: a GGUF model and its vision projector).
///
/// A package is used only when the caller's check passes it; the app checks its files against the
/// signed model catalog, so a package whose files or marker changed after install is never loaded.
/// When several versions of a package are present, the newest that passes wins, so an approved
/// update takes effect the moment its directory is published, and a newer copy that is incomplete
/// or changed never shadows a working older one.
/// </summary>
public sealed class ManagedPaddleOcrModelCatalog : IPaddleOcrModelCatalog
{
    public const string ModelFileName = "inference.onnx";
    public const string ConfigurationFileName = "inference.yml";

    /// <summary>The package of the vision OCR model the accurate tier reads with.</summary>
    public const string VisionModelId = "paddleocr-vl-1.6";

    private const string PackagesDirectory = "packages";
    private const string DetectionModelId = "ppocr-v6-small-det";
    private const string UnifiedRecognitionModelId = "ppocr-v6-small-rec";

    /// <summary>The normalized tags the unified PP-OCRv6 recognizer's dictionary covers.</summary>
    private static readonly string[] UnifiedLanguages =
        ["de", "en", "es", "fr", "it", "ja", "pl", "pt", "tr", "zh-hans", "zh-hant"];

    /// <summary>Languages PP-OCRv6 does not read, by primary subtag, and the recognizer that does.</summary>
    private static readonly IReadOnlyDictionary<string, string> LanguageRecognizers =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["ko"] = "ppocr-v5-rec-ko" };

    private readonly string _packagesRoot;
    private readonly Func<string, string, string?> _packageProblem;
    private readonly HashSet<string> _skipped = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="managedRoot">The model root that holds <c>packages/{modelId}/{version}</c>.</param>
    /// <param name="packageProblem">Why a package (model id, version) must not be used, or null.</param>
    public ManagedPaddleOcrModelCatalog(string managedRoot, Func<string, string, string?> packageProblem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        ArgumentNullException.ThrowIfNull(packageProblem);
        _packagesRoot = Path.Combine(Path.GetFullPath(managedRoot), PackagesDirectory);
        _packageProblem = packageProblem;
    }

    public IReadOnlyList<string> InstalledLanguageTags
    {
        get
        {
            var tags = new SortedSet<string>(StringComparer.Ordinal);
            if (FindModel(DetectionModelId) is null)
            {
                return [];
            }

            if (FindModel(UnifiedRecognitionModelId) is not null)
            {
                tags.UnionWith(UnifiedLanguages);
            }

            foreach ((string language, string modelId) in LanguageRecognizers)
            {
                if (FindModel(modelId) is not null)
                {
                    tags.Add(language);
                }
            }

            return [.. tags];
        }
    }

    public bool TryResolve(
        string? languageTag,
        PaddleOcrTier tier,
        [NotNullWhen(true)] out PaddleOcrModelSet? modelSet)
    {
        modelSet = null;
        if (string.IsNullOrWhiteSpace(languageTag) ||
            string.Equals(languageTag, "auto", StringComparison.OrdinalIgnoreCase) ||
            PackageIdsFor(tier, languageTag) is not [string detectionId, string recognitionId, ..] ||
            FindModel(detectionId) is not { } detection ||
            FindModel(recognitionId) is not { } recognition)
        {
            return false;
        }

        string? vision = null;
        if (tier == PaddleOcrTier.Accurate && (vision = FindVisionPackage()) is null)
        {
            return false;
        }

        modelSet = new PaddleOcrModelSet(NormalizeLanguageTag(languageTag), detection, recognition, vision);
        return true;
    }

    /// <summary>The newest intact installed version directory of the vision OCR package, or null.</summary>
    public string? FindVisionPackage() => ResolveNewestIntactVersionDirectory(VisionModelId);

    /// <summary>
    /// The package ids reading <paramref name="languageTag"/> at <paramref name="tier"/> needs, in
    /// install order (detector, CPU recognizer, then the vision model for the accurate tier), or null
    /// when no PP-OCR recognizer covers the language. The accurate tier keeps the CPU recognizer
    /// because it is what reads on a machine without a usable GPU. Whether the catalog publishes
    /// them is the caller's question.
    /// </summary>
    public static IReadOnlyList<string>? PackageIdsFor(PaddleOcrTier tier, string languageTag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageTag);
        string normalized = NormalizeLanguageTag(languageTag);
        string primary = normalized.Split('-')[0];
        string? recognizer = LanguageRecognizers.TryGetValue(primary, out string? own)
            ? own
            : UnifiedLanguages.Contains(normalized, StringComparer.Ordinal) ||
                UnifiedLanguages.Contains(primary, StringComparer.Ordinal)
                ? UnifiedRecognitionModelId
                : null;
        return recognizer is null
            ? null
            : tier == PaddleOcrTier.Accurate
                ? [DetectionModelId, recognizer, VisionModelId]
                : [DetectionModelId, recognizer];
    }

    /// <summary>
    /// Reduces a BCP-47 tag to the <c>language</c> or <c>language-script</c> form the packages are
    /// named with. Region is dropped except for Chinese, where it is the only thing that says which
    /// script is meant; the mapping is the usual one and anything unrecognised is left as simplified,
    /// which is what a game shipped without a script subtag overwhelmingly is.
    /// </summary>
    public static string NormalizeLanguageTag(string languageTag)
    {
        string[] parts = languageTag.Split('-', StringSplitOptions.RemoveEmptyEntries);
        string primary = parts[0].ToLowerInvariant();
        string? script = null;
        string? region = null;
        for (int index = 1; index < parts.Length; index++)
        {
            string part = parts[index];
            if (script is null && part.Length == 4 && part.All(char.IsAsciiLetter))
            {
                script = part.ToLowerInvariant();
            }
            else if (region is null && part.Length == 2 && part.All(char.IsAsciiLetter))
            {
                region = part.ToUpperInvariant();
            }
        }

        if (script is null && primary is "zh")
        {
            script = region is "TW" or "HK" or "MO" ? "hant" : "hans";
        }

        return script is null ? primary : $"{primary}-{script}";
    }

    /// <summary>
    /// The newest version directory of <paramref name="modelId"/> whose installation is intact, or
    /// null. A newer version that is not is skipped and logged once per catalog.
    /// </summary>
    private string? ResolveNewestIntactVersionDirectory(string modelId)
    {
        string modelDirectory = Path.Combine(_packagesRoot, modelId);
        if (!Directory.Exists(modelDirectory))
        {
            return null;
        }

        foreach (string candidate in Directory.EnumerateDirectories(modelDirectory)
                     .Order(Comparer<string>.Create((left, right) =>
                         CompareVersions(Path.GetFileName(right), Path.GetFileName(left)))))
        {
            string version = Path.GetFileName(candidate);
            if (_packageProblem(modelId, version) is not { } problem)
            {
                return candidate;
            }

            lock (_skipped)
            {
                if (_skipped.Add($"{candidate}|{problem}"))
                {
                    Trace.TraceWarning($"InfiniTranseon OCR: {modelId} {version} is not used: {problem}.");
                }
            }
        }

        return null;
    }

    /// <summary>Dotted numeric segments compare numerically; anything else falls back to ordinal.</summary>
    public static int CompareVersions(string left, string right)
    {
        string[] leftParts = left.Split('.');
        string[] rightParts = right.Split('.');
        int count = Math.Max(leftParts.Length, rightParts.Length);
        for (int index = 0; index < count; index++)
        {
            int leftValue = 0;
            int rightValue = 0;
            bool leftNumeric = index < leftParts.Length && int.TryParse(leftParts[index], out leftValue);
            bool rightNumeric = index < rightParts.Length && int.TryParse(rightParts[index], out rightValue);
            if (!leftNumeric || !rightNumeric)
            {
                return string.CompareOrdinal(left, right);
            }

            if (leftValue != rightValue)
            {
                return leftValue.CompareTo(rightValue);
            }
        }

        return 0;
    }

    /// <summary>
    /// The package's model file in its newest intact version, or null when none is installed.
    /// </summary>
    private string? FindModel(string modelId)
    {
        if (ResolveNewestIntactVersionDirectory(modelId) is not { } version)
        {
            return null;
        }

        string model = Path.Combine(version, ModelFileName);
        return File.Exists(model) ? model : null;
    }
}
using System.Diagnostics.CodeAnalysis;

namespace InfiniTranseon.Core.Ocr;

/// <summary>
/// The local recognition tiers. Both use PP-OCRv6 detection and the unified PP-OCRv6 recognizer;
/// the accurate one runs the larger "medium" models.
/// </summary>
public enum PaddleOcrTier
{
    /// <summary>PP-OCRv6 small: the default local tier.</summary>
    Balanced,

    /// <summary>PP-OCRv6 medium: more accurate, several times the download and per-crop time.</summary>
    Accurate,
}

/// <summary>
/// The two models one reading needs: each path is a package's <c>inference.onnx</c>, with the
/// package's <c>inference.yml</c> (thresholds, input shape, character dictionary) beside it.
/// </summary>
public sealed record PaddleOcrModelSet(
    string LanguageTag,
    string DetectionModelPath,
    string RecognitionModelPath);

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
/// A tier is a detector, <c>ppocr-v6-{size}-det</c>, plus a recognizer. PP-OCRv6 reads Chinese,
/// English, Japanese and the Latin-script languages with one recognizer, <c>ppocr-v6-{size}-rec</c>;
/// a language it does not cover uses its own recognizer from an earlier generation when the catalog
/// has one (Korean: PP-OCRv5 <c>ppocr-v5-rec-ko</c>), with the tier's detector.
///
/// When several explicitly installed versions of a package are present, the newest wins, so an
/// approved update takes effect the moment its directory is published and never leaves the app
/// running the older files.
/// </summary>
public sealed class ManagedPaddleOcrModelCatalog : IPaddleOcrModelCatalog
{
    public const string ModelFileName = "inference.onnx";
    public const string ConfigurationFileName = "inference.yml";

    private const string PackagesDirectory = "packages";

    /// <summary>The normalized tags the unified PP-OCRv6 recognizer's dictionary covers.</summary>
    private static readonly string[] UnifiedLanguages =
        ["de", "en", "es", "fr", "it", "ja", "pl", "pt", "tr", "zh-hans", "zh-hant"];

    /// <summary>Languages PP-OCRv6 does not read, by primary subtag, and the recognizer that does.</summary>
    private static readonly IReadOnlyDictionary<string, string> LanguageRecognizers =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["ko"] = "ppocr-v5-rec-ko" };

    private static readonly PaddleOcrTier[] Tiers = [PaddleOcrTier.Balanced, PaddleOcrTier.Accurate];

    private readonly string _packagesRoot;

    public ManagedPaddleOcrModelCatalog(string managedRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        _packagesRoot = Path.Combine(Path.GetFullPath(managedRoot), PackagesDirectory);
    }

    public IReadOnlyList<string> InstalledLanguageTags
    {
        get
        {
            var tags = new SortedSet<string>(StringComparer.Ordinal);
            foreach (PaddleOcrTier tier in Tiers)
            {
                if (FindModel(DetectionModelId(tier)) is null)
                {
                    continue;
                }

                if (FindModel(UnifiedRecognitionModelId(tier)) is not null)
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
            PackageIdsFor(tier, languageTag) is not [string detectionId, string recognitionId] ||
            FindModel(detectionId) is not { } detection ||
            FindModel(recognitionId) is not { } recognition)
        {
            return false;
        }

        modelSet = new PaddleOcrModelSet(NormalizeLanguageTag(languageTag), detection, recognition);
        return true;
    }

    /// <summary>
    /// The package ids reading <paramref name="languageTag"/> at <paramref name="tier"/> needs, in
    /// install order (detector, recognizer), or null when no PP-OCR recognizer covers the language.
    /// Whether the catalog publishes them is the caller's question.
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
                ? UnifiedRecognitionModelId(tier)
                : null;
        return recognizer is null ? null : [DetectionModelId(tier), recognizer];
    }

    private static string Size(PaddleOcrTier tier) => tier == PaddleOcrTier.Accurate ? "medium" : "small";

    private static string DetectionModelId(PaddleOcrTier tier) => $"ppocr-v6-{Size(tier)}-det";

    private static string UnifiedRecognitionModelId(PaddleOcrTier tier) => $"ppocr-v6-{Size(tier)}-rec";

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

    private string? ResolveNewestVersionDirectory(string modelId)
    {
        string modelDirectory = Path.Combine(_packagesRoot, modelId);
        if (!Directory.Exists(modelDirectory))
        {
            return null;
        }

        string? newest = null;
        foreach (string candidate in Directory.EnumerateDirectories(modelDirectory))
        {
            if (newest is null ||
                CompareVersions(Path.GetFileName(candidate), Path.GetFileName(newest)) > 0)
            {
                newest = candidate;
            }
        }

        return newest;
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
    /// The package's model file in its newest installed version, or null when it is not installed.
    /// </summary>
    private string? FindModel(string modelId)
    {
        if (ResolveNewestVersionDirectory(modelId) is not { } version)
        {
            return null;
        }

        string model = Path.Combine(version, ModelFileName);
        return File.Exists(model) ? model : null;
    }
}
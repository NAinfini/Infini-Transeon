using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniTranseon.Core.Ocr;

namespace InfiniTranseon.Core.Tests.Ocr;

public sealed class PaddleOcrModelCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "infini-ppocr-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("ja", "ja")]
    [InlineData("ja-JP", "ja")]
    [InlineData("en-US", "en")]
    [InlineData("zh", "zh-hans")]
    [InlineData("zh-CN", "zh-hans")]
    [InlineData("zh-Hans-CN", "zh-hans")]
    [InlineData("zh-TW", "zh-hant")]
    [InlineData("zh-Hant-HK", "zh-hant")]
    [InlineData("KO-kr", "ko")]
    public void NormalizesTagsToPackageNames(string tag, string expected) =>
        Assert.Equal(expected, ManagedPaddleOcrModelCatalog.NormalizeLanguageTag(tag));

    [Fact]
    public void OrdersVersionsNumericallyRatherThanAlphabetically() =>
        Assert.True(ManagedPaddleOcrModelCatalog.CompareVersions("1.10.0", "1.9.0") > 0);

    [Fact]
    public void ReportsNothingInstalledWhenTheRootIsAbsent()
    {
        var catalog = new ManagedPaddleOcrModelCatalog(_root);
        Assert.Empty(catalog.InstalledLanguageTags);
        Assert.False(catalog.TryResolve("ja", PaddleOcrTier.Balanced, out _));
    }

    /// <summary>
    /// A tier is the detector plus a recognizer: the unified PP-OCRv6 one for the languages it
    /// covers, the language's own one (Korean, PP-OCRv5) otherwise, and none for a language neither
    /// covers. Detection lives in its own package, so a recognizer alone is not reported as usable.
    /// The accurate tier adds the vision model and resolves only once it is installed.
    /// </summary>
    [Fact]
    public void ResolvesATierToItsDetectorAndTheLanguagesRecognizer()
    {
        Install("ppocr-v6-small-rec", "6.0.0");
        Install("ppocr-v5-rec-ko", "5.0.0");
        var catalog = new ManagedPaddleOcrModelCatalog(_root);
        Assert.Empty(catalog.InstalledLanguageTags);
        Assert.False(catalog.TryResolve("ja-JP", PaddleOcrTier.Balanced, out _));

        Install("ppocr-v6-small-det", "6.0.0");
        Assert.Contains("ko", catalog.InstalledLanguageTags);
        Assert.Contains("zh-hant", catalog.InstalledLanguageTags);

        Assert.True(catalog.TryResolve("ja-JP", PaddleOcrTier.Balanced, out PaddleOcrModelSet? japanese));
        Assert.Equal("ja", japanese!.LanguageTag);
        Assert.Equal(Model("ppocr-v6-small-det", "6.0.0"), japanese.DetectionModelPath);
        Assert.Equal(Model("ppocr-v6-small-rec", "6.0.0"), japanese.RecognitionModelPath);

        Assert.True(catalog.TryResolve("ko-KR", PaddleOcrTier.Balanced, out PaddleOcrModelSet? korean));
        Assert.Equal(Model("ppocr-v5-rec-ko", "5.0.0"), korean!.RecognitionModelPath);

        Assert.False(catalog.TryResolve("th", PaddleOcrTier.Balanced, out _));
        Assert.Null(ManagedPaddleOcrModelCatalog.PackageIdsFor(PaddleOcrTier.Balanced, "th"));
        Assert.False(catalog.TryResolve("ja", PaddleOcrTier.Accurate, out _));
        Assert.Equal(
            ["ppocr-v6-small-det", "ppocr-v5-rec-ko", ManagedPaddleOcrModelCatalog.VisionModelId],
            ManagedPaddleOcrModelCatalog.PackageIdsFor(PaddleOcrTier.Accurate, "ko"));

        string vision = Path.Combine(_root, "packages", ManagedPaddleOcrModelCatalog.VisionModelId, "1");
        Install(ManagedPaddleOcrModelCatalog.VisionModelId, "1", "model.gguf");
        Assert.True(catalog.TryResolve("ja", PaddleOcrTier.Accurate, out PaddleOcrModelSet? accurate));
        Assert.Equal(vision, accurate!.VisionPackageDirectory);
        Assert.Equal(japanese.RecognitionModelPath, accurate.RecognitionModelPath);
    }

    /// <summary>
    /// An approved update publishes the new version before retiring the old one, so both are on disk
    /// for a moment. The app must already be running the new files by then. A newer copy whose model
    /// was changed (same size, other bytes) or never finished is not used; the older intact one is.
    /// </summary>
    [Fact]
    public void PrefersTheNewestIntactVersionWhileAnOldCopyIsStillPresent()
    {
        Install("ppocr-v6-small-det", "6.0.0");
        Install("ppocr-v6-small-det", "6.10.0");
        Install("ppocr-v6-small-rec", "6.0.0");

        Assert.True(new ManagedPaddleOcrModelCatalog(_root)
            .TryResolve("en", PaddleOcrTier.Balanced, out PaddleOcrModelSet? resolved));
        Assert.Equal(Model("ppocr-v6-small-det", "6.10.0"), resolved!.DetectionModelPath);

        File.WriteAllText(Model("ppocr-v6-small-det", "6.10.0"), "not a real modeL");
        Directory.CreateDirectory(Path.GetDirectoryName(Model("ppocr-v6-small-det", "6.11.0"))!);
        File.WriteAllText(Model("ppocr-v6-small-det", "6.11.0"), "not a real model");
        Assert.True(new ManagedPaddleOcrModelCatalog(_root)
            .TryResolve("en", PaddleOcrTier.Balanced, out resolved));
        Assert.Equal(Model("ppocr-v6-small-det", "6.0.0"), resolved!.DetectionModelPath);
    }

    /// <summary>
    /// "auto" has no answer here: the runtime reads it with Windows. Returning some installed
    /// language would read Japanese with a Korean model and produce confident nonsense.
    /// </summary>
    [Fact]
    public void RefusesAutomaticLanguageSelection()
    {
        Install("ppocr-v6-small-det", "6.0.0");
        Install("ppocr-v6-small-rec", "6.0.0");

        var catalog = new ManagedPaddleOcrModelCatalog(_root);
        Assert.False(catalog.TryResolve("auto", PaddleOcrTier.Balanced, out _));
        Assert.False(catalog.TryResolve(null, PaddleOcrTier.Balanced, out _));
    }

    /// <summary>
    /// Everything that differs between PP-OCR generations comes from the package's inference.yml:
    /// detection thresholds, recognition height, and the dictionary in YAML's quoting (a quote
    /// character is written '''' and must come back as one ').
    /// </summary>
    [Fact]
    public void ReadsThePackagesOwnConfiguration()
    {
        Install("det", "1");
        File.WriteAllText(
            Path.ChangeExtension(Model("det", "1"), ".yml"),
            "PostProcess:\n  box_thresh: 0.45\n  name: DBPostProcess\n  thresh: 0.2\n  unclip_ratio: 1.4\n");
        Install("rec", "1");
        File.WriteAllText(
            Path.ChangeExtension(Model("rec", "1"), ".yml"),
            "PreProcess:\n  transform_ops:\n  - DecodeImage:\n      img_mode: BGR\n  - RecResizeImg:\n" +
            "      image_shape:\n      - 3\n      - 48\n      - 320\nPostProcess:\n  name: CTCLabelDecode\n" +
            "  character_dict:\n  - '!'\n  - ''''\n  - ~\n  - あ\n");

        Assert.Equal(
            new DetectionSettings(0.2f, 0.45, 1.4),
            PaddleOcrConfiguration.ReadDetection(Model("det", "1")));
        RecognitionSettings recognition = PaddleOcrConfiguration.ReadRecognition(Model("rec", "1"));
        Assert.Equal(48, recognition.InputHeight);
        Assert.Equal(["!", "'", "~", "あ"], recognition.Characters);
    }

    private string Model(string modelId, string version) =>
        Path.Combine(_root, "packages", modelId, version, ManagedPaddleOcrModelCatalog.ModelFileName);

    /// <summary>A package as the installer leaves it: the file and the marker that lists it.</summary>
    private void Install(
        string modelId,
        string version,
        string fileName = ManagedPaddleOcrModelCatalog.ModelFileName,
        string content = "not a real model")
    {
        string directory = Path.Combine(_root, "packages", modelId, version);
        Directory.CreateDirectory(directory);
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        File.WriteAllBytes(Path.Combine(directory, fileName), bytes);
        File.WriteAllText(
            Path.Combine(directory, "installation.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                catalogSequence = 1,
                modelId,
                version,
                runtime = "test",
                installedAtUtc = DateTimeOffset.UtcNow,
                files = new[]
                {
                    new
                    {
                        relativePath = fileName,
                        byteSize = bytes.LongLength,
                        sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                    },
                },
            }));
    }}

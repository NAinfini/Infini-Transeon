using System.Text;
using InfiniTranseon.App.Controls;
using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Fakes;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.Contracts.Security;
using InfiniTranseon.Core.Settings;
using InfiniTranseon.Core.Translation.Local;
using InfiniTranseon.Core.Updates;

namespace InfiniTranseon.App.Tests;

public sealed class LocalModelManagementTests
{
    private const string PublicKey =
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";

    [Fact]
    public void MissingAndInvalidCatalogsAreExplicitAndNeverCreateAnHttpClient()
    {
        using var temp = new TempDirectory();
        int httpClients = 0;
        LocalModelManagementService missing = CreateService(
            temp.Path,
            Path.Combine(temp.Path, "missing.json"),
            () =>
            {
                httpClients++;
                return new HttpClient();
            });

        LocalModelCatalogView missingSnapshot = missing.GetSnapshot();

        Assert.Equal(LocalModelCatalogState.Missing, missingSnapshot.State);
        Assert.Contains("not included", missingSnapshot.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(missingSnapshot.Packages);
        Assert.Equal(0, httpClients);

        string invalidPath = Path.Combine(temp.Path, "invalid.json");
        File.WriteAllText(invalidPath, """{"schemaVersion":1}""");
        LocalModelManagementService invalid = CreateService(
            temp.Path,
            invalidPath,
            () =>
            {
                httpClients++;
                return new HttpClient();
            });

        LocalModelCatalogView invalidSnapshot = invalid.GetSnapshot();

        Assert.Equal(LocalModelCatalogState.Invalid, invalidSnapshot.State);
        Assert.Contains("could not be verified", invalidSnapshot.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(invalidSnapshot.Packages);
        Assert.Equal(0, httpClients);
    }

    [Fact]
    public async Task VerifiedCatalogProjectsRealModelMetadataWithoutDownloading()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        string catalogPath = Path.Combine(temp.Path, "catalog.json");
        await File.WriteAllTextAsync(catalogPath, SignedCatalog, ct);
        int httpClients = 0;
        var manager = CreateService(
            temp.Path,
            catalogPath,
            () =>
            {
                httpClients++;
                return new HttpClient();
            });
        var settings = new RealSettingsService(
            new ApplicationSettingsRepository(Path.Combine(temp.Path, "settings.db")),
            new FakeSecretReferenceService(),
            TestResourceText.Lookup,
            new CustomRestAdapterStore(Path.Combine(temp.Path, "adapters.json")),
            manager);

        ProviderRow model = Assert.Single(
            await settings.GetProvidersAsync(ct),
            row => row.ModelId == "ja-en-basic");

        Assert.Equal("Japanese Basic", model.Name);
        Assert.Equal("Apache-2.0", model.ModelLicense);
        Assert.Equal("phrase-table-v1", model.ModelRuntime);
        Assert.Equal("7 B", model.ModelDownloadSize);
        // The catalog declares "ja" and "en"; the row names them in the language the user reads.
        Assert.Contains("Japanese → English", model.Detail, StringComparison.Ordinal);
        Assert.True(model.CanDownloadModel);
        Assert.False(model.CanRemoveModel);
        Assert.False(model.IsSelectable);
        Assert.Equal(StatusSeverity.Neutral, model.StateSeverity);
        Assert.Equal(0, httpClients);
    }

    /// <summary>
    /// Windows recognition belongs in the local section even though nothing installs it, otherwise
    /// the section understates what the machine can already read. It offers no install and no
    /// removal, and it names its languages rather than listing recognizer tags — one name per
    /// language, so the en-US and en-GB recognizers read as English rather than as "English, English".
    /// </summary>
    [Theory]
    [InlineData(new[] { "en-US", "en-GB", "ja-JP", "zh-Hans-CN" }, StatusSeverity.Success)]
    [InlineData(new string[0], StatusSeverity.Warning)]
    public async Task WindowsRecognitionIsListedAsAPackageTheMachineAlreadyHas(
        string[] recognizerTags,
        StatusSeverity expected)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        string catalogPath = Path.Combine(temp.Path, "catalog.json");
        await File.WriteAllTextAsync(catalogPath, SignedCatalog, ct);
        var settings = new RealSettingsService(
            new ApplicationSettingsRepository(Path.Combine(temp.Path, "settings.db")),
            new FakeSecretReferenceService(),
            TestResourceText.Lookup,
            new CustomRestAdapterStore(Path.Combine(temp.Path, "adapters.json")),
            CreateService(temp.Path, catalogPath, () => new HttpClient()),
            ocrBackend: null,
            new WindowsOcrLanguageAvailability(windowsRecognizerTags: () => recognizerTags));

        ProviderRow windows = Assert.Single(
            await settings.GetProvidersAsync(ct),
            row => row.Id == "ocr.windows");

        Assert.True(windows.IsOcrProvider);
        Assert.True(windows.IsLocalModel);
        Assert.False(windows.CanDownloadModel);
        Assert.False(windows.CanRemoveModel);
        Assert.Equal(expected, windows.StateSeverity);
        if (recognizerTags.Length > 0)
        {
            Assert.Contains(
                "English, Japanese, Chinese (Simplified)",
                windows.Detail,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OcrPackageIsExplicitlyInstallableButNeverExposedAsATranslator()
    {
        var package = new LocalModelPackageView(
            "ppocr-v5-rec-ko",
            "5.0.0",
            "PP-OCRv5 Korean text recognition",
            "Apache-2.0",
            LocalModelRuntimeAvailability.PpOcrOnnxRuntime,
            ["ko"],
            [],
            13_514_826,
            "models/ppocr-v5-rec-ko/5.0.0",
            LocalModelInstallState.NotInstalled);

        using var temp = new TempDirectory();
        var settings = new RealSettingsService(
            new ApplicationSettingsRepository(Path.Combine(temp.Path, "settings.db")),
            new FakeSecretReferenceService(),
            TestResourceText.Lookup);
        ProviderRow row = settings.ToLocalModelRow(package, strictOffline: false);

        Assert.Equal("OCR · local", row.Kind);
        Assert.Equal("ocr.local.ppocr-v5-rec-ko", row.Id);
        Assert.False(row.IsTranslationProvider);
        Assert.True(row.IsOcrProvider);
        Assert.False(row.IsSelectable);
        Assert.True(row.CanDownloadModel);
    }

    [Fact]
    public async Task InstallRequiresApprovalAndStrictOfflineRejectsBeforeNetworkConstruction()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        string catalogPath = Path.Combine(temp.Path, "catalog.json");
        await File.WriteAllTextAsync(catalogPath, SignedCatalog, ct);
        int httpClients = 0;
        var manager = CreateService(
            temp.Path,
            catalogPath,
            () =>
            {
                httpClients++;
                return new HttpClient();
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.InstallAsync(
            "ja-en-basic",
            "1",
            userApproved: false,
            strictOffline: false,
            progress: null,
            ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.InstallAsync(
            "ja-en-basic",
            "1",
            userApproved: true,
            strictOffline: true,
            progress: null,
            ct).AsTask());

        Assert.Equal(0, httpClients);
    }

    [Fact]
    public async Task InstalledPackageRemainsVisibleAndRemovableWithoutACatalog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        string package = Path.Combine(
            temp.Path,
            "models",
            "packages",
            "retired-model",
            "1");
        Directory.CreateDirectory(package);
        await File.WriteAllTextAsync(
            Path.Combine(package, "installation.json"),
            "{}",
            ct);
        var manager = CreateService(
            temp.Path,
            Path.Combine(temp.Path, "missing.json"),
            () => throw new InvalidOperationException(
                "Inventory and removal must not create an HTTP client."));

        LocalModelCatalogView snapshot = manager.GetSnapshot();
        LocalModelPackageView retired = Assert.Single(snapshot.Packages);

        Assert.Equal(LocalModelCatalogState.Missing, snapshot.State);
        Assert.Equal(LocalModelInstallState.Uncatalogued, retired.State);
        Assert.Equal("retired-model", retired.ModelId);

        await manager.RemoveAsync(
            retired.ModelId,
            retired.Version,
            userConfirmed: true,
            ct);

        Assert.False(Directory.Exists(package));
    }

    [Fact]
    public async Task ActiveModelLeaseBlocksRemovalUntilTheEngineReleasesIt()
    {
        using var temp = new TempDirectory();
        string package = Path.Combine(
            temp.Path,
            "models",
            "packages",
            "hy-mt3-1.8b",
            "1");
        Directory.CreateDirectory(package);
        await File.WriteAllTextAsync(
            Path.Combine(package, "installation.json"),
            "{}",
            TestContext.Current.CancellationToken);
        var usage = new LocalModelManagementService.ModelUsageTracker();
        LocalModelManagementService manager = CreateUsageTrackedService(temp.Path, usage);

        IDisposable lease = manager.AcquireUsage("hy-mt3-1.8b", "1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveAsync(
            "hy-mt3-1.8b",
            "1",
            userConfirmed: true,
            TestContext.Current.CancellationToken).AsTask());
        lease.Dispose();
        await manager.RemoveAsync(
            "hy-mt3-1.8b",
            "1",
            userConfirmed: true,
            TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(package));
    }

    [Fact]
    public async Task RemovalReservationRejectsLeaseAcquiredAfterTheActiveCheck()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        string package = Path.Combine(
            temp.Path,
            "models",
            "packages",
            "hy-mt3-1.8b",
            "1");
        Directory.CreateDirectory(package);
        await File.WriteAllTextAsync(Path.Combine(package, "installation.json"), "{}", ct);
        var usage = new LocalModelManagementService.ModelUsageTracker();
        var removalReserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowRemoval = new ManualResetEventSlim();
        LocalModelManagementService manager = CreateUsageTrackedService(
            temp.Path,
            usage,
            (modelId, version) =>
            {
                IDisposable reservation = usage.BeginRemoval(modelId, version);
                removalReserved.TrySetResult();
                if (!allowRemoval.Wait(TimeSpan.FromSeconds(10)))
                {
                    reservation.Dispose();
                    throw new TimeoutException("The removal concurrency test did not resume.");
                }
                return reservation;
            });

        Task removal = Task.Run(async () => await manager.RemoveAsync(
            "hy-mt3-1.8b",
            "1",
            userConfirmed: true,
            ct), ct);
        await removalReserved.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        try
        {
            Assert.True(Directory.Exists(package));
            Assert.Throws<LocalModelRemovalInProgressException>(() => manager.AcquireUsage("hy-mt3-1.8b", "1"));
        }
        finally
        {
            allowRemoval.Set();
        }

        await removal.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(Directory.Exists(package));
    }

    /// <summary>
    /// Local OCR loads a package only when its files match the signed catalog. A model file swapped
    /// for other bytes of the same size, with the installation marker rewritten to match it, passes
    /// any check that trusts the marker; it must still be refused.
    /// </summary>
    [Fact]
    public async Task OcrPackageWhoseFilesNoLongerMatchTheSignedCatalogIsNotUsed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        string catalogPath = Path.Combine(temp.Path, "catalog.json");
        await File.WriteAllTextAsync(catalogPath, SignedOcrCatalog, ct);
        string models = Path.Combine(temp.Path, "models");
        InstallOcrPackage(models, "ppocr-v6-small-det", "det-model", "det-yml");
        InstallOcrPackage(models, "ppocr-v6-small-rec", "rec-model", "rec-yml");
        LocalModelManagementService manager = CreateService(temp.Path, catalogPath, () => new HttpClient());
        var ocr = new InfiniTranseon.Core.Ocr.ManagedPaddleOcrModelCatalog(models, manager.SignedPackageProblem);

        Assert.True(ocr.TryResolve("ja", InfiniTranseon.Core.Ocr.PaddleOcrTier.Balanced, out _));

        InstallOcrPackage(models, "ppocr-v6-small-det", "det-modeX", "det-yml");
        Assert.Equal("marker", manager.SignedPackageProblem("ppocr-v6-small-det", "6.0.0"));
        Assert.False(ocr.TryResolve("ja", InfiniTranseon.Core.Ocr.PaddleOcrTier.Balanced, out _));
    }

    /// <summary>Writes a package and an installation marker that lists exactly what was written.</summary>
    private static void InstallOcrPackage(string models, string modelId, string onnx, string yml)
    {
        string directory = Path.Combine(models, "packages", modelId, "6.0.0");
        Directory.CreateDirectory(directory);
        var files = new List<object>();
        foreach ((string name, string content) in new[] { ("inference.onnx", onnx), ("inference.yml", yml) })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            File.WriteAllBytes(Path.Combine(directory, name), bytes);
            files.Add(new
            {
                relativePath = name,
                byteSize = bytes.LongLength,
                sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            });
        }
        File.WriteAllText(
            Path.Combine(directory, "installation.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                catalogSequence = 1,
                modelId,
                version = "6.0.0",
                runtime = LocalModelRuntimeAvailability.PpOcrOnnxRuntime,
                installedAtUtc = DateTimeOffset.UtcNow,
                files,
            }));
    }

    private static LocalModelManagementService CreateUsageTrackedService(
        string root,
        LocalModelManagementService.ModelUsageTracker usage,
        Func<string, string, IDisposable>? beginModelRemoval = null) =>
        new(
            new ModelCatalogService(
                new SignatureVerifier(new Ed25519TrustRootSet(
                    new Ed25519PublicKey("rfc8032", Convert.FromHexString(PublicKey)),
                    null,
                    [])),
                new SignedSequenceState()),
            new ModelPackageService(
                () => throw new InvalidOperationException(),
                Path.Combine(root, "models"),
                beginModelRemoval: beginModelRemoval ?? usage.BeginRemoval),
            Path.Combine(root, "missing.json"),
            static _ => false,
            usage: usage);

    private static LocalModelManagementService CreateService(
        string root,
        string catalogPath,
        Func<HttpClient> httpClientFactory) =>
        new(
            new ModelCatalogService(
                new SignatureVerifier(new Ed25519TrustRootSet(
                    new Ed25519PublicKey("rfc8032", Convert.FromHexString(PublicKey)),
                    null,
                    [])),
                new SignedSequenceState()),
            new ModelPackageService(httpClientFactory, Path.Combine(root, "models")),
            catalogPath,
            static _ => false);

    private const string SignedCatalog = """
        {
          "schemaVersion": 1,
          "catalogSequence": 1,
          "publishedAtUtc": "2026-07-24T00:00:00+00:00",
          "models": [
            {
              "modelId": "ja-en-basic",
              "version": "1",
              "licenseSpdx": "Apache-2.0",
              "runtime": "phrase-table-v1",
              "opset": 0,
              "architectures": ["win-x64"],
              "downloadOrigins": ["https://models.example.test/"],
              "files": [
                {
                  "relativePath": "phrase-tables/ja-en-basic.json",
                  "byteSize": 7,
                  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                }
              ],
              "displayName": "Japanese Basic",
              "sourceLanguages": ["ja"],
              "targetLanguages": ["en"]
            }
          ],
          "signatures": [
            {
              "keyId": "rfc8032",
              "algorithm": "Ed25519",
              "signature": "pNQPIOvpHj2MvRjPm76ZEj57XcgHVYfwSxlnu9jI7uVi6eqXgbHY1aXnB8XbIDYvDpi1P/v96Fy4UKBAndR1AQ=="
            }
          ]
        }
        """;

    /// <summary>Two PP-OCR packages, signed with the RFC 8032 test key.</summary>
    private const string SignedOcrCatalog = """
        {
          "schemaVersion": 1,
          "catalogSequence": 1,
          "publishedAtUtc": "2026-12-01T00:00:00+00:00",
          "models": [
            {
              "modelId": "ppocr-v6-small-det",
              "version": "6.0.0",
              "licenseSpdx": "Apache-2.0",
              "runtime": "ppocr-onnx-v6",
              "opset": 14,
              "architectures": ["win-x64"],
              "downloadOrigins": ["https://models.example.test/"],
              "files": [
                { "relativePath": "inference.onnx", "byteSize": 9, "sha256": "99c09b3f09a17b1f626545eb1b8f732bd3bf621a603b6a948fb271dba7784585" },
                { "relativePath": "inference.yml", "byteSize": 7, "sha256": "fe5060c7fb454f425e7b6a309aec1b90989f63c208f41d2cb864020187627f98" }
              ]
            },
            {
              "modelId": "ppocr-v6-small-rec",
              "version": "6.0.0",
              "licenseSpdx": "Apache-2.0",
              "runtime": "ppocr-onnx-v6",
              "opset": 14,
              "architectures": ["win-x64"],
              "downloadOrigins": ["https://models.example.test/"],
              "files": [
                { "relativePath": "inference.onnx", "byteSize": 9, "sha256": "3958092ac074021bc1fb33aa9a01ca1e182d1712b0ffd5212f069402105623ef" },
                { "relativePath": "inference.yml", "byteSize": 7, "sha256": "b126a8f4cdccf33c31468c2455a426101a084c11e66a52010506f0ff9eb977b8" }
              ]
            }
          ],
          "signatures": [
            {
              "keyId": "rfc8032",
              "algorithm": "Ed25519",
              "signature": "EoeBnaDWyyFWug08FSvWARJrMufVgjuBbPEdTAJGylU2OJ2FeAx8AKn7IlmohDz8CST2bkd49wM/F8xz1R4IDA=="
            }
          ]
        }
        """;

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "infini-app-model-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

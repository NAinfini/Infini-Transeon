using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Privacy;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Runtime;
using InfiniTranseon.Core.Scheduling;
using InfiniTranseon.Core.Settings;
using InfiniTranseon.Core.Translation;
using InfiniTranseon.Core.Translation.Local;
using InfiniTranseon.Core.Translation.Rest;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// What the local model worker reported once its models loaded, why local OCR stopped reading
/// with the vision model, or why the worker did not start; exactly one of the three is set.
/// <c>Gpu</c> is the adapter the worker was given and the Vulkan drivers it was kept from loading,
/// on reports about a worker launch.
/// </summary>
public sealed record LocalModelReport(
    LocalWorkerReady? Ready,
    string? VisionFallbackCode,
    GpuAdapterChoice? Gpu = null,
    LocalWorkerStartException? WorkerFailure = null);

/// <summary>
/// Locally installed models held open in one worker process: a translator wired as a provider, the
/// vision OCR model, or both on one GPU context. The worker process and the usage leases live exactly
/// as long as the caller keeps this: dropping it lets the models be updated or removed again.
/// </summary>
public sealed class LocalWorkerLease : IDisposable
{
    private readonly IDisposable _usage;
    private readonly Task _warm;

    public LocalWorkerLease(
        ProviderRegistration? registration,
        LocalWorkerSessionManager sessions,
        IDisposable usage,
        bool hostsVision,
        Action<LocalModelReport>? onReport = null,
        bool warm = true)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(usage);
        Registration = registration;
        Sessions = sessions;
        HostsVision = hostsVision;
        _usage = usage;
        _warm = warm ? WarmAsync(sessions, onReport) : Task.CompletedTask;
    }

    /// <summary>The translation provider this worker serves; null for an OCR-only worker.</summary>
    public ProviderRegistration? Registration { get; }

    public LocalWorkerSessionManager Sessions { get; }

    /// <summary>Whether the vision OCR model was asked of this worker.</summary>
    public bool HostsVision { get; }

    /// <summary>
    /// A warmed lease exists because something is about to use the models, so the worker is launched
    /// either way; starting it here moves the multi-gigabyte model read and the GPU warm-up off the
    /// first line instead of leaving the first line of a session seconds behind every later one.
    /// A worker that does not start is reported once here, with its cause, so the page can say that
    /// local translation failed rather than leave every line to fail on its own.
    /// </summary>
    internal static async Task WarmAsync(
        LocalWorkerSessionManager sessions,
        Action<LocalModelReport>? onReport)
    {
        try
        {
            await sessions.WarmAsync(CancellationToken.None).ConfigureAwait(false);
            if (sessions.Ready is { } ready)
                onReport?.Invoke(new LocalModelReport(ready, null));
        }
        catch (Exception exception)
        {
            onReport?.Invoke(new LocalModelReport(null, null, WorkerFailure:
                exception as LocalWorkerStartException ??
                new LocalWorkerStartException(LocalWorkerStartException.StartFailedCode, exception)));
        }
    }

    public void Dispose()
    {
        try
        {
            _warm.GetAwaiter().GetResult();
            Sessions.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            _usage.Dispose();
        }
    }
}

/// <summary>
/// Builds the real EngineHost runtime for a resolved profile binding: the shipped provider
/// registry, cloud OCR router, backend assembler, and the facade over the launcher/restart
/// machinery. <see cref="BuiltInProviderSpecs"/> projects its single provider definition list
/// into both this runtime and <see cref="ProviderCatalog"/>.
/// </summary>
public static class EngineRuntimeComposition
{
    // Deliberate, visible configuration defaults — not hidden fallbacks. Every value is a
    // deployment decision documented here and pinned so the credential bindings stay stable.
    public const string OpenAiDefaultModel = "gpt-4o-mini";
    public const string GrokDefaultModel = "grok-4.6";
    public const string OpenRouterDefaultModel = "liquid/lfm-2.5-2.6b:free";
    public const string DeepSeekDefaultModel = "deepseek-v4-flash";
    public const string QwenDefaultModel = "qwen3.7-plus";
    public const string QianfanDefaultModel = "ernie-5.0";
    public const string AnthropicDefaultModel = "claude-sonnet-5";
    public const string GeminiDefaultModel = "gemini-3.6-flash";
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The GPU every model worker of this process runs on, picked once before any launch.</summary>
    private static readonly Lazy<GpuAdapterChoice?> PreferredGpu =
        new(() => LocalModelRuntimeAvailability.PreferredGpu(InstallDirectory.Path));

    /// <summary>Whether the model worker has a GPU to run the vision OCR model on.</summary>
    public static bool HasUsableGpu() => PreferredGpu.Value is not null;

    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);
    public const int MaximumOutputCharacters = 8_192;
    public const int MaximumOutputTokens = 4_096;

    /// <summary>Provider ids for models that run on this machine. The provider list writes these
    /// ids, profiles store them, and the runtime resolves them, so the shape lives in one place.
    /// </summary>
    public const string LocalTranslationProviderIdPrefix = "translation.local.";

    public static string LocalTranslationProviderId(string modelId) =>
        LocalTranslationProviderIdPrefix + modelId;

    /// <summary>DeepL Pro endpoint definition shared by runtime and credential catalog.</summary>
    public static DeclarativeRestAdapterDefinition DeepLDefinition { get; } =
        BuiltInProviderDefinitions.DeepL(freeEndpoint: false);

    /// <summary>DeepL API Free endpoint. A free key is rejected by the Pro host, so it is a separate
    /// provider with its own id and credential slot rather than a hidden endpoint switch.</summary>
    public static DeclarativeRestAdapterDefinition DeepLFreeDefinition { get; } =
        BuiltInProviderDefinitions.DeepL(freeEndpoint: true);

    /// <summary>NiuTrans HTTPS text translation endpoint with automatic source detection.</summary>
    public static DeclarativeRestAdapterDefinition NiuTransDefinition { get; } =
        BuiltInProviderDefinitions.NiuTrans();

    /// <summary>Yandex Cloud Translate v2 with source-language auto detection.</summary>
    public static DeclarativeRestAdapterDefinition YandexDefinition { get; } =
        BuiltInProviderDefinitions.Yandex();

    /// <summary>Baidu general text translation endpoint and bound APP ID/secret references.</summary>
    public static BaiduTranslationOptions BaiduTranslationOptions { get; } = new(
        new Uri("https://fanyi-api.baidu.com/api/trans/vip/translate"),
        "translation.baidu.app-id",
        "translation.baidu.secret",
        ProxyPolicy.System);

    /// <summary>Alibaba Cloud TranslateGeneral endpoint and long-lived RAM credentials.</summary>
    public static AlibabaTranslationOptions AlibabaTranslationOptions { get; } = new(
        new Uri("https://mt.aliyuncs.com/"),
        "translation.alibaba.access-key-id",
        "translation.alibaba.access-key-secret",
        SecurityTokenReference: null,
        ProxyPolicy: ProxyPolicy.System,
        IncludeContext: true);

    /// <summary>Azure Translator v3 global endpoint; regionless single-service keys are supported.</summary>
    public static AzureTranslatorOptions AzureTranslationOptions { get; } = new(
        new Uri("https://api.cognitive.microsofttranslator.com/"),
        "translation.azure-ai.api-key",
        Region: null,
        ProxyPolicy: ProxyPolicy.System);

    /// <summary>Youdao Zhiyun text translation v3 with the game domain model.</summary>
    public static YoudaoTranslationOptions YoudaoTranslationOptions { get; } = new(
        new Uri("https://openapi.youdao.com/api"),
        "translation.youdao.app-key",
        "translation.youdao.app-secret",
        ProxyPolicy.System,
        Domain: "game");

    public static GoogleServiceAccountTokenOptions GoogleTranslationTokenOptions { get; } = new(
        new Uri("https://oauth2.googleapis.com/token"),
        "translation.google-cloud.service-account-json",
        ProxyPolicy.System);

    public static GoogleCloudTranslationOptions GoogleTranslationOptions { get; } = new(
        new Uri(
            "https://translation.googleapis.com/v3/projects/_/locations/global:translateText"),
        ProxyPolicy.System);

    /// <summary>OpenAI-compatible options shared by runtime and credential catalog.</summary>
    public static OpenAiCompatibleOptions OpenAiOptions { get; } =
        BuiltInProviderDefinitions.OpenAi(OpenAiDefaultModel, "llm.openai");

    /// <summary>xAI's official OpenAI-compatible chat-completions endpoint.</summary>
    public static OpenAiCompatibleOptions GrokOptions { get; } =
        BuiltInProviderDefinitions.Grok(GrokDefaultModel, "llm.grok");

    /// <summary>Use a specific free language model; the free router can select a safety classifier.</summary>
    public static OpenAiCompatibleOptions OpenRouterOptions { get; } =
        BuiltInProviderDefinitions.OpenRouter(OpenRouterDefaultModel, "llm.openrouter");

    /// <summary>DeepSeek's official OpenAI-compatible endpoint.</summary>
    public static OpenAiCompatibleOptions DeepSeekOptions { get; } =
        BuiltInProviderDefinitions.DeepSeek(DeepSeekDefaultModel, "llm.deepseek");

    /// <summary>Alibaba Model Studio's OpenAI-compatible public endpoint.</summary>
    public static OpenAiCompatibleOptions QwenOptions { get; } =
        BuiltInProviderDefinitions.QwenModelStudio(QwenDefaultModel, "llm.qwen-model-studio");

    /// <summary>Baidu Qianfan's OpenAI-compatible v2 endpoint.</summary>
    public static OpenAiCompatibleOptions QianfanOptions { get; } =
        BuiltInProviderDefinitions.BaiduQianfan(QianfanDefaultModel, "llm.baidu-qianfan");

    /// <summary>Anthropic Messages streaming endpoint.</summary>
    public static AnthropicProviderOptions AnthropicOptions { get; } = new(
        new Uri("https://api.anthropic.com/v1/messages"),
        AnthropicDefaultModel,
        "llm.anthropic",
        ProxyPolicy.System,
        IncludeGameContext: true,
        IncludeRecentHistory: true);

    /// <summary>Google Gemini streaming content endpoint.</summary>
    public static GeminiProviderOptions GeminiOptions { get; } = new(
        new Uri(
            $"https://generativelanguage.googleapis.com/v1beta/models/{GeminiDefaultModel}:streamGenerateContent"),
        "llm.gemini",
        ProxyPolicy.System,
        IncludeGameContext: true,
        IncludeRecentHistory: true);

    /// <summary>Google Vision REST endpoint used by the cloud OCR adapter.</summary>
    public static GoogleVisionOcrOptions GoogleVisionOptions { get; } = new(
        new Uri("https://vision.googleapis.com/v1/images:annotate"),
        "ocr.google-cloud-vision",
        ProxyPolicy.System);

    /// <summary>Baidu accurate OCR with automatic language detection and position data.</summary>
    public static BaiduOcrOptions BaiduOcrOptions { get; } = new(
        new Uri("https://aip.baidubce.com/oauth/2.0/token"),
        new Uri("https://aip.baidubce.com/rest/2.0/ocr/v1/accurate"),
        "ocr.baidu.client-id",
        "ocr.baidu.client-secret",
        ProxyPolicy.System);

    /// <summary>Tencent Cloud GeneralBasicOCR endpoint.</summary>
    public static TencentCloudOcrOptions TencentOcrOptions { get; } = new(
        new Uri("https://ocr.tencentcloudapi.com/"),
        "ap-guangzhou",
        "ocr.tencent-cloud.secret-id",
        "ocr.tencent-cloud.secret-key",
        SessionTokenReference: null,
        ProxyPolicy: ProxyPolicy.System);

    public static AzureVisionOcrOptions AzureVisionPlaceholderOptions { get; } = new(
        new Uri("https://configuration.invalid/"),
        "ocr.azure-ai-vision.api-key",
        ProxyPolicy.System);

    // App-lifetime clients are partitioned by provider origin and proxy policy. The pool disables
    // redirects/cookies and caps connections and response headers; providers add request headers.
    private static readonly ProviderHttpClientPool HttpClients = new();

    private static readonly RuntimeEngineHostRestartPolicy RestartPolicy = new(
        maxAttempts: 3,
        window: TimeSpan.FromMinutes(5),
        initialDelay: TimeSpan.FromSeconds(1),
        maxDelay: TimeSpan.FromSeconds(30));

    // After the first readable screen, stabilize changes before replacing active translations.
    private static readonly TextStabilizerOptions Stabilizer = new(
        StableFrameCount: 2,
        MinimumDelay: TimeSpan.FromMilliseconds(150),
        MaximumWait: TimeSpan.FromSeconds(2));

    public static ProviderRegistry BuildProviderRegistry(
        IBoundCredentialStore credentials,
        IReadOnlyList<DeclarativeRestAdapterDefinition>? customAdapters = null,
        IReadOnlyList<ProviderRegistration>? additionalRegistrations = null,
        bool strictOffline = false,
        IReadOnlyDictionary<string, string>? providerEndpoints = null,
        IReadOnlyDictionary<string, string>? providerModels = null,
        IReadOnlyDictionary<string, ModelReasoningEffort>? providerReasoningEfforts = null,
        IReadOnlyList<CustomOpenAiCompatibleDefinition>? customOpenAiProviders = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        IReadOnlyDictionary<string, string> endpoints = providerEndpoints ??
            new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string> models = providerModels ??
            new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, ModelReasoningEffort> reasoningEfforts =
            providerReasoningEfforts ??
            new Dictionary<string, ModelReasoningEffort>(StringComparer.Ordinal);
        List<ProviderRegistration> registrations = strictOffline
            ? []
            : new List<ProviderRegistration>(
                BuiltInProviderSpecs.CreateTranslationRegistrations(
                    credentials,
                    endpoints,
                    models,
                    reasoningEfforts,
                    customOpenAiProviders));
        if (!strictOffline)
        {
            foreach (DeclarativeRestAdapterDefinition definition in customAdapters ?? [])
            {
                registrations.Add(new ProviderRegistration(
                    ProviderDescriptor.Online(
                        definition.Id,
                        ProviderKind.Translation,
                        $"custom-rest-v{definition.SchemaVersion}"),
                    () => new DeclarativeRestProvider(
                        definition,
                        ClientFor(definition.Id, definition.Endpoint, ProxyPolicy.System),
                        credentials)));
            }
        }
        registrations.AddRange((additionalRegistrations ?? []).Where(registration =>
            !strictOffline || !registration.Descriptor.RequiresNetwork));

        return new ProviderRegistry(registrations);
    }

    public static IReadOnlyList<OcrProviderRegistration> BuildCloudOcrRegistrations(
        IBoundCredentialStore credentials,
        IReadOnlyDictionary<string, string>? providerEndpoints = null,
        bool strictOffline = false)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (strictOffline) return [];
        return BuiltInProviderSpecs.CreateOcrRegistrations(
            credentials,
            providerEndpoints ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    /// <summary>Creates a one-shot engine runtime for a launch of the given profile binding.</summary>
    public static IEngineRuntime CreateEngine(
        RuntimeProfileBinding binding,
        IBoundCredentialStore credentials,
        IRuntimeTranslationRecordSink? historySink,
        string databasePath,
        IReadOnlyList<DeclarativeRestAdapterDefinition>? customAdapters = null,
        AppPerformancePreset performancePreset = AppPerformancePreset.Balanced,
        bool reducedMotion = false,
        IReadOnlyDictionary<string, string>? providerEndpoints = null,
        LocalModelManagementService? localModels = null,
        AppDataOptions? appData = null,
        OcrBackendPreference ocrBackend = OcrBackendPreference.Automatic,
        IReadOnlyDictionary<string, string>? providerModels = null,
        IReadOnlyDictionary<string, ModelReasoningEffort>? providerReasoningEfforts = null,
        IReadOnlyList<CustomOpenAiCompatibleDefinition>? customOpenAiProviders = null,
        Action<LocalModelReport>? onLocalModels = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        // OCR packages are used only when their files match the signed model catalog.
        var paddleCatalog = appData is null || localModels is null
            ? null
            : new ManagedPaddleOcrModelCatalog(appData.ModelDirectory, localModels.SignedPackageProblem);
        var ocrAvailability = new WindowsOcrLanguageAvailability(
            installedModelLanguages: () => paddleCatalog?.InstalledLanguageTags ?? []);
        // Each language's route is settled once per launch, because the vision model loads with the
        // worker now or not at all; a language automatic could not read with the accurate tier is
        // logged once, with the reason.
        Func<string, string?> accurateProblem = OcrRuntimeBackendResolver.AccurateProblem(paddleCatalog, HasUsableGpu);
        var routes = new Dictionary<string, OcrRoute>(StringComparer.OrdinalIgnoreCase);
        OcrRoute RouteFor(string? language)
        {
            lock (routes)
            {
                if (routes.TryGetValue(language ?? string.Empty, out OcrRoute route)) return route;
                route = OcrRuntimeBackendResolver.Route(ocrBackend, ocrAvailability, language, accurateProblem);
                routes[language ?? string.Empty] = route;
                if (route.AccurateProblem is { } problem)
                    onLocalModels?.Invoke(new LocalModelReport(null, problem));
                return route;
            }
        }
        // The accurate OCR tier reads with the vision model, which loads into the same worker as the
        // local translator so the two share one GPU context.
        string? vision = EnabledRegions(binding.Profile).Any(region => !region.Ocr.UseCloudOcr &&
                RouteFor(region.Ocr.RecognitionLanguage) is { Backend: RuntimeOcrBackend.Local, Tier: PaddleOcrTier.Accurate })
            ? paddleCatalog?.FindVisionPackage()
            : null;
        LocalProviderResources local = CreateLocalProviders(binding, localModels, appData, vision, onLocalModels);
        bool strictOffline = binding.Profile.StrictOffline;
        OnlineProviderService? providers = null;
        try
        {
            providers = new OnlineProviderService(
                BuildProviderRegistry(
                    credentials,
                    customAdapters,
                    local.Registrations,
                    strictOffline,
                    providerEndpoints,
                    providerModels,
                    providerReasoningEfforts,
                    customOpenAiProviders),
                new ProviderServiceLimits());
            EngineRuntimeBackendFactory backendFactory = EngineRuntimeBackendAssembler.CreateFactory(
                new EngineRuntimeBackendOptions(binding, providers, CommandTimeout, Stabilizer)
                {
                    HistorySink = historySink,
                    CloudOcrProviders = BuildCloudOcrRegistrations(
                        credentials,
                        providerEndpoints,
                        strictOffline),
                    TranslationMemory = new TranslationMemory(
                        new TranslationMemoryOptions(
                            PersistentEnabled: UsesPersistentTranslationMemory(binding.Profile),
                            FuzzyEnabled: false),
                        databasePath),
                    Corrections = new CorrectionStore(databasePath),
                    PerformanceSettings = new PerformanceRuntimeSettings
                    {
                        Preset = performancePreset switch
                        {
                            AppPerformancePreset.Eco => PerformancePreset.Eco,
                            AppPerformancePreset.Performance => PerformancePreset.Performance,
                            _ => PerformancePreset.Balanced,
                        },
                    },
                    ReducedMotion = reducedMotion,
                    OcrBackendResolver = language => RouteFor(language).Backend,
                    LocalOcrProbeFactory = paddleCatalog is null
                        ? null
                        : () => new PaddleOcrProbe(
                            new ManagedPaddleOcrModelCatalog(appData!.ModelDirectory, localModels!.SignedPackageProblem),
                            language => RouteFor(language).Tier,
                            modelSet => AcquirePaddleOcrUsage(localModels!, modelSet),
                            local.VisionWorker is { } worker ? VisionReader(worker) : null,
                            code => OnVisionFallback(local.VisionWorker, code, onLocalModels),
                            local.VisionWorker is { } running ? () => running.Ready?.WorkerSessionEpoch : null),
                });
            return EngineRuntimeService.CreateForLaunch(
                EngineHostLocator.Locate(),
                HandshakeTimeout,
                backendFactory,
                RestartPolicy,
                lifetimeResource: new EngineProviderResources(providers, local));
        }
        catch
        {
            providers?.Dispose();
            local.Dispose();
            throw;
        }
    }

    private static IDisposable AcquirePaddleOcrUsage(
        LocalModelManagementService localModels,
        PaddleOcrModelSet modelSet)
    {
        ArgumentNullException.ThrowIfNull(localModels);
        ArgumentNullException.ThrowIfNull(modelSet);
        var identities = new HashSet<(string ModelId, string Version)>();
        foreach (string path in new[] { modelSet.DetectionModelPath, modelSet.RecognitionModelPath })
        {
            DirectoryInfo version = Directory.GetParent(path)
                ?? throw new InvalidDataException("OCR model path has no package version.");
            DirectoryInfo model = version.Parent
                ?? throw new InvalidDataException("OCR model path has no package identity.");
            identities.Add((model.Name, version.Name));
        }

        var leases = new List<IDisposable>(identities.Count);
        try
        {
            foreach ((string modelId, string version) in identities)
                leases.Add(localModels.AcquireUsage(modelId, version));
            return new OwnedModelLeases(leases);
        }
        catch (LocalModelRemovalInProgressException exception)
        {
            foreach (IDisposable lease in leases) lease.Dispose();
            throw new PaddleOcrUnavailableException(
                PaddleOcrUnavailableException.ModelBusyCode,
                exception.Message);
        }
        catch
        {
            foreach (IDisposable lease in leases) lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Records why OCR read without the vision model. A failed worker session is retired by its
    /// session manager; the worker is started again here when nothing else asks for it (a worker
    /// that hosts only the vision model), and its ready report records the recovery.
    /// </summary>
    private static void OnVisionFallback(
        LocalWorkerSessionManager? worker,
        string code,
        Action<LocalModelReport>? onLocalModels)
    {
        onLocalModels?.Invoke(new LocalModelReport(null, code));
        if (worker is not null && code == PaddleOcrUnavailableException.VisionWorkerFailedCode)
            _ = LocalWorkerLease.WarmAsync(worker, onLocalModels);
    }

    /// <summary>
    /// Reads OCR blocks through the worker's vision model. A worker without one (no usable GPU)
    /// answers <c>local.ocrNotLoaded</c>, which is the CPU fallback. A worker that answers this block
    /// without text fails the block alone; a request that does not reach the worker or get its
    /// answer back is reported as an unavailable runtime, which skips that worker session.
    /// </summary>
    private static VisionBlockReader VisionReader(LocalWorkerSessionManager sessions) =>
        async (width, height, rgb, maximumOutputCharacters, cancellationToken) =>
        {
            LocalTranslationOutcome outcome;
            try
            {
                outcome = await sessions.RecognizeAsync(
                    width, height, rgb, maximumOutputCharacters, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                !cancellationToken.IsCancellationRequested)
            {
                throw new PaddleOcrUnavailableException(
                    PaddleOcrUnavailableException.RuntimeUnavailableCode, exception.Message);
            }

            return outcome switch
            {
                { Success: true } => outcome.Text ?? string.Empty,
                { ErrorCode: "local.ocrNotLoaded" } => null,
                _ => throw new PaddleOcrUnavailableException(
                    PaddleOcrUnavailableException.VisionBlockFailedCode,
                    $"The model worker could not read the block: {outcome.ErrorCode}."),
            };
        };

    private sealed class OwnedModelLeases(IReadOnlyList<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (int index = leases.Count - 1; index >= 0; index--)
                leases[index].Dispose();
        }
    }

    internal static HashSet<string> ReferencedLocalProviderIds(ProfileDocument profile) =>
        LocalProviderIds(profile, channel => new[] { channel.InitialProviderId }
            .Concat(channel.FallbackProviderIds)
            .Concat(channel.RefinementSteps.Select(step => step.ProviderId)));

    /// <summary>The local translators some enabled channel starts each line with.</summary>
    internal static HashSet<string> PrimaryLocalProviderIds(ProfileDocument profile) =>
        LocalProviderIds(profile, channel => [channel.InitialProviderId]);

    private static HashSet<string> LocalProviderIds(
        ProfileDocument profile,
        Func<ProfileTranslationChannel, IEnumerable<string>> providers)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return EnabledTranslationChannels(profile)
            .SelectMany(providers)
            .Where(providerId => providerId.StartsWith(
                LocalTranslationProviderIdPrefix,
                StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
    }

    internal static bool UsesPersistentTranslationMemory(ProfileDocument profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return EnabledTranslationChannels(profile).Any(channel => channel.PersistentCacheEnabled);
    }

    private static IEnumerable<ProfileTranslationChannel> EnabledTranslationChannels(
        ProfileDocument profile) => EnabledRegions(profile)
        .Where(region => region.TranslationEnabled)
        .SelectMany(region => region.TranslationChannels)
        .Where(channel => channel.Enabled);

    private static IEnumerable<ProfileRegion> EnabledRegions(ProfileDocument profile) => profile.Targets
        .Where(target => target.Enabled)
        .SelectMany(target => target.Regions.Concat(target.RemainingAreaRegion is null
            ? []
            : [target.RemainingAreaRegion]))
        .Where(region => region.Enabled);

    private static LocalProviderResources CreateLocalProviders(
        RuntimeProfileBinding binding,
        LocalModelManagementService? localModels,
        AppDataOptions? appData,
        string? visionPackage,
        Action<LocalModelReport>? onReport)
    {
        if (localModels is null || appData is null)
            return new LocalProviderResources();

        HashSet<string> primary = PrimaryLocalProviderIds(binding.Profile);
        var resources = new LocalProviderResources();
        try
        {
            // Only the translators lines start with are loaded now and kept loaded; a fallback or
            // refinement model loads on the first line that needs it and unloads when idle, so a
            // profile whose primary works never holds a second model in VRAM.
            foreach (string providerId in ReferencedLocalProviderIds(binding.Profile)
                         .OrderBy(id => !primary.Contains(id))
                         .ThenBy(id => id, StringComparer.Ordinal))
            {
                bool onDemand = !primary.Contains(providerId);
                // The first primary local translator also hosts the vision OCR model.
                string? vision = !onDemand && resources.VisionWorker is null ? visionPackage : null;
                if (CreateLocalTranslationProvider(providerId, localModels, appData, vision, onReport, onDemand) is { } lease)
                    resources.Add(lease);
            }
            if (visionPackage is not null && resources.VisionWorker is null)
                resources.Add(CreateLocalWorker(null, visionPackage, localModels, appData, onReport));
            return resources;
        }
        catch
        {
            resources.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Serves <paramref name="providerId"/> from a model installed on this machine, or returns null
    /// when no installed package answers to that id. Disposing releases the worker and the usage
    /// lease that keeps the package from being removed underneath it.
    ///
    /// Both the running engine and the wizard's translation test resolve local translators here, so
    /// a model the provider list offers is a model both of them can actually run. With
    /// <paramref name="visionPackage"/>, the same worker also hosts the vision OCR model. An
    /// <paramref name="onDemand"/> worker starts with its first request and stops when idle.
    /// </summary>
    public static LocalWorkerLease? CreateLocalTranslationProvider(
        string providerId,
        LocalModelManagementService localModels,
        AppDataOptions appData,
        string? visionPackage = null,
        Action<LocalModelReport>? onReport = null,
        bool onDemand = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(localModels);
        ArgumentNullException.ThrowIfNull(appData);

        LocalModelPackageView? model = localModels.GetSnapshot().Packages.FirstOrDefault(package =>
            package.State == LocalModelInstallState.Installed &&
            string.Equals(
                LocalTranslationProviderId(package.ModelId),
                providerId,
                StringComparison.Ordinal));
        return model is null
            ? null
            : CreateLocalWorker((providerId, model), visionPackage, localModels, appData, onReport, onDemand);
    }

    private static LocalWorkerLease CreateLocalWorker(
        (string ProviderId, LocalModelPackageView Package)? translator,
        string? visionPackage,
        LocalModelManagementService localModels,
        AppDataOptions appData,
        Action<LocalModelReport>? onReport,
        bool onDemand = false)
    {
        // The vision package directory is packages/{modelId}/{version}.
        (string ModelId, string Version)? vision = visionPackage is null
            ? null
            : (Path.GetFileName(Path.GetDirectoryName(visionPackage)!), Path.GetFileName(visionPackage));
        string scratch = Path.Combine(
            appData.ModelDirectory,
            ".worker-scratch",
            string.Join('+', new[]
            {
                translator is { } t ? $"{t.Package.ModelId}-{t.Package.Version}" : null,
                vision is { } v ? $"{v.ModelId}-{v.Version}" : null,
            }.OfType<string>()));
        var sandbox = new LocalWorkerSandboxOptions(
            Path.Combine(
                InstallDirectory.Path,
                LocalModelRuntimeAvailability.WorkerExecutableName),
            WorkerAssemblyPath: null,
            translator?.Package.PackageDirectory ?? string.Empty,
            scratch,
            LocalWorkerProtocol.DefaultMaximumCommittedBytes,
            HandshakeTimeout,
            OcrModelDirectory: visionPackage ?? string.Empty,
            VulkanDriver: PreferredGpu.Value?.VulkanDriver ?? string.Empty);
        GpuAdapterChoice? gpu = PreferredGpu.Value;
        Action<LocalModelReport>? report = onReport is null ? null : value => onReport(value with { Gpu = gpu });
        // A worker every line uses is pinned rather than idle-retired: its models are multi-gigabyte
        // files, and reloading them costs seconds that land inside a single attempt's timeout. A
        // player who reads one line, plays for a minute and reads the next would pay that reload
        // every time. The lease below bounds its life instead — it is disposed with the runtime
        // session that resolved it. An on-demand worker (fallback, refinement) is needed only when
        // something else failed, so it gives its VRAM back when idle and pays the reload then.
        var sessions = new LocalWorkerSessionManager(
            async cancellationToken => await LocalWorkerSandboxLauncher.LaunchAsync(
                sandbox,
                cancellationToken).ConfigureAwait(false),
            LocalWorkerSessionManagerOptions.FromData(pinWarm: !onDemand));
        var usages = new List<IDisposable>(2);
        try
        {
            if (translator is { } translation)
                usages.Add(localModels.AcquireUsage(translation.Package.ModelId, translation.Package.Version));
            if (vision is { } visionModel)
                usages.Add(localModels.AcquireUsage(visionModel.ModelId, visionModel.Version));
            return new LocalWorkerLease(
                translator is { } provider
                    ? new ProviderRegistration(
                        new LocalTranslationProvider(provider.ProviderId, provider.Package.ModelId, sessions).Descriptor,
                        () => new LocalTranslationProvider(provider.ProviderId, provider.Package.ModelId, sessions))
                    : null,
                sessions,
                new OwnedModelLeases(usages),
                hostsVision: vision is not null,
                report,
                warm: !onDemand);
        }
        catch
        {
            foreach (IDisposable usage in usages) usage.Dispose();
            sessions.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private sealed class EngineProviderResources(
        OnlineProviderService providers,
        LocalProviderResources local) : IDisposable
    {
        public void Dispose()
        {
            providers.Dispose();
            local.Dispose();
        }
    }

    private sealed class LocalProviderResources : IDisposable
    {
        private readonly List<LocalWorkerLease> _leases = [];

        public List<ProviderRegistration> Registrations { get; } = [];

        /// <summary>The worker that hosts the vision OCR model, when one does.</summary>
        public LocalWorkerSessionManager? VisionWorker { get; private set; }

        public void Add(LocalWorkerLease lease)
        {
            if (lease.Registration is { } registration)
                Registrations.Add(registration);
            if (lease.HostsVision)
                VisionWorker = lease.Sessions;
            _leases.Add(lease);
        }

        public void Dispose()
        {
            foreach (LocalWorkerLease lease in _leases)
                lease.Dispose();
        }
    }

    internal static HttpClient ClientFor(
        string providerId,
        Uri endpoint,
        ProxyPolicy proxyPolicy)
    {
        var origin = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
        return HttpClients.GetClient(new ProviderHttpOrigin(providerId, origin, proxyPolicy));
    }
}

using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.App.State;
using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Core.Diagnostics;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Privacy;
using InfiniTranseon.Core.Probes;
using InfiniTranseon.Core.Settings;
using InfiniTranseon.Core.Storage;
using InfiniTranseon.Core.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace InfiniTranseon.App.Composition;

/// <summary>
/// Composition root for the control application. Registration is kept free of WinUI types so the
/// graph is exercised by unit tests. Production registers only real implementations; the test
/// project supplies its own doubles.
/// </summary>
public static class PresentationComposition
{
    /// <summary>Runtime state shared by the real services.</summary>
    public static IServiceCollection AddRuntimeState(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<RuntimeCapabilitiesService>();
        services.AddSingleton<RuntimeStateStore>();
        services.AddSingleton<RuntimeEventHub>();
        return services;
    }

    /// <summary>
    /// Real Core-backed content services. The data root directory is created eagerly when each store is
    /// constructed; a failure to create it or open the database propagates out of <see cref="BuildReal"/>
    /// so startup opens the recovery window instead of silently falling back to in-memory data.
    /// </summary>
    public static IServiceCollection AddRealPresentationServices(
        this IServiceCollection services,
        AppDataOptions options,
        ResourceTextLookup text)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(text);

        services.AddSingleton(options);

        services.AddSingleton(_ =>
        {
            options.EnsureRootExists();
            return new ProfileRepository(options.DatabasePath);
        });
        services.AddSingleton(_ =>
        {
            options.EnsureRootExists();
            return new ApplicationSettingsRepository(options.DatabasePath);
        });
        services.AddSingleton(_ =>
        {
            options.EnsureRootExists();
            return new CustomRestAdapterStore(options.CustomRestAdaptersPath);
        });
        services.AddSingleton<IBoundCredentialStore>(_ => new GenericCredentialStore(options.CredentialNamespace));
        services.AddSingleton<AppStatusLog>();
        services.AddSingleton<AppCrashReporter>();
        services.AddSingleton(provider => LocalModelManagementService.CreateProduction(
            options,
            provider.GetRequiredService<AppStatusLog>()));

        services.AddSingleton<ISecretReferenceService>(provider =>
        {
            CustomRestAdapterStore customAdapters =
                provider.GetRequiredService<CustomRestAdapterStore>();
            return new RealSecretReferenceService(
                provider.GetRequiredService<IBoundCredentialStore>(),
                provider.GetRequiredService<ApplicationSettingsRepository>(),
                () => ProviderCatalog.Default
                    .Concat(customAdapters.GetCatalogProviders())
                    .ToArray());
        });
        services.AddSingleton<OcrBackendPreferenceSource>();
        services.AddSingleton<ISettingsService>(provider => new RealSettingsService(
            provider.GetRequiredService<ApplicationSettingsRepository>(),
            provider.GetRequiredService<ISecretReferenceService>(),
            text,
            provider.GetRequiredService<CustomRestAdapterStore>(),
            provider.GetRequiredService<LocalModelManagementService>(),
            provider.GetRequiredService<OcrBackendPreferenceSource>(),
            provider.GetRequiredService<IOcrLanguageAvailability>()));
        services.AddSingleton<IReleaseUpdateClient>(_ =>
            ReleaseUpdateComposition.CreateClient(options));
        services.AddSingleton<IAppUpdateService>(provider => new RealAppUpdateService(
            provider.GetRequiredService<IReleaseUpdateClient>(),
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<IRuntimeControlService>(),
            options,
            ReleaseUpdateComposition.CurrentApplicationVersion(),
            provider.GetRequiredService<AppStatusLog>()));
        services.AddSingleton(provider => new RealProfileService(
            provider.GetRequiredService<ProfileRepository>(),
            provider.GetRequiredService<ICaptureProbe>(),
            text,
            options.DatabasePath));
        services.AddSingleton<IProfileService>(provider => provider.GetRequiredService<RealProfileService>());
        services.AddSingleton<IProfileTargetDirectory>(provider => provider.GetRequiredService<RealProfileService>());
        services.AddSingleton<IWorkbenchService>(provider => new RealWorkbenchService(
            provider.GetRequiredService<ProfileRepository>(),
            provider.GetRequiredService<IRuntimeControlService>(),
            provider.GetRequiredService<RuntimeCapabilitiesService>(),
            provider.GetRequiredService<ISettingsService>()));
        services.AddSingleton<IHistoryService>(provider => new RealHistoryService(
            options,
            provider.GetRequiredService<ProfileRepository>(),
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<IRuntimeControlService>()));
        services.AddSingleton<IDiagnosticsService>(_ => new RealDiagnosticsService(options));
        services.AddSingleton(provider => new Bridge.AppBridgeServices(
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<ICaptureProbe>(),
            provider.GetRequiredService<IStillFrameProbe>(),
            provider.GetRequiredService<IOcrProbe>(),
            provider.GetRequiredService<ISecretReferenceService>(),
            provider.GetRequiredService<ITranslationProbe>(),
            provider.GetRequiredService<IProfileService>(),
            provider.GetRequiredService<IWorkbenchService>(),
            provider.GetRequiredService<IRuntimeControlService>(),
            provider.GetRequiredService<IHistoryService>(),
            provider.GetRequiredService<IGlossaryService>(),
            provider.GetRequiredService<IDiagnosticsService>(),
            provider.GetRequiredService<RuntimeEventHub>(),
            provider.GetRequiredService<IAppUpdateService>(),
            provider.GetRequiredService<CustomRestAdapterStore>(),
            provider.GetRequiredService<LocalModelManagementService>(),
            provider.GetRequiredService<IOcrLanguageAvailability>(),
            provider.GetRequiredService<IProfileTargetDirectory>(),
            text));
        services.AddSingleton<IGlossaryService>(provider => new RealGlossaryService(
            provider.GetRequiredService<ProfileRepository>(),
            provider.GetRequiredService<IRuntimeControlService>()));

        // Real probes: capture enumerates live windows/monitors; overlay pixel preview is not carried
        // by protocol v1 and throws the typed unsupported exception; OCR runs in-process on the same
        // Windows.Media.Ocr engine the native runtime uses, so the wizard's test reads what the
        // profile will read; the translation probe exercises the provider the caller selected, with
        // that provider's own credential bindings — the same ones the runtime uses.
        services.AddSingleton<ICaptureProbe, CaptureProbe>();
        services.AddSingleton<IStillFrameProbe, StillFrameProbe>();
        services.AddSingleton<IOverlayPreviewRenderer, OverlayPreviewRenderer>();

        // OCR has two backends: Windows, which needs nothing installed, and the local models, which
        // read every language they cover, with PaddleOCR-VL where it can run. Which one runs is
        // decided per recognition, because both sides change while the app is open.
        services.AddSingleton<IPaddleOcrModelCatalog>(provider => new ManagedPaddleOcrModelCatalog(
            options.ModelDirectory,
            provider.GetRequiredService<LocalModelManagementService>().SignedPackageProblem));
        services.AddSingleton<IOcrLanguageAvailability>(provider =>
        {
            IPaddleOcrModelCatalog catalog = provider.GetRequiredService<IPaddleOcrModelCatalog>();
            return new WindowsOcrLanguageAvailability(
                installedModelLanguages: () => catalog.InstalledLanguageTags);
        });
        services.AddSingleton<IOcrProbe>(provider =>
        {
            OcrBackendPreferenceSource preference =
                provider.GetRequiredService<OcrBackendPreferenceSource>();
            IOcrLanguageAvailability availability = provider.GetRequiredService<IOcrLanguageAvailability>();
            // The same rule as the runtime, so the test reads at the tier the runtime will.
            Func<string, string?> accurateProblem = OcrRuntimeBackendResolver.AccurateProblem(
                provider.GetRequiredService<IPaddleOcrModelCatalog>(), EngineRuntimeComposition.HasUsableGpu);
            return new SelectingOcrProbe(
                new WindowsMediaOcrProbe(),
                new PaddleOcrProbe(
                    provider.GetRequiredService<IPaddleOcrModelCatalog>(),
                    language => OcrRuntimeBackendResolver.Route(
                        OcrRuntimeBackendResolver.ToPreference(preference.Current),
                        availability, language, accurateProblem).Tier,
                    // The wizard's test starts no model worker, so the accurate tier's test reads
                    // with the CPU recognizer; the log says so once.
                    visionFallback: code => provider.GetRequiredService<AppStatusLog>().Record(new StatusEvent(
                        DateTimeOffset.UtcNow,
                        "app.model",
                        "localModels.visionFallback",
                        "status.app.model",
                        StatusEventSeverity.Information,
                        new Dictionary<string, StatusArgument> { ["reason"] = StatusArgument.Id(code) }))),
                availability,
                () => preference.Current,
                accurateProblem);
        });
        services.AddSingleton<ITranslationProbe>(provider => new CatalogTranslationProbe(
            provider.GetRequiredService<IBoundCredentialStore>(),
            provider.GetRequiredService<CustomRestAdapterStore>(),
            provider.GetRequiredService<LocalModelManagementService>(),
            provider.GetRequiredService<ISettingsService>(),
            options));

        // Real engine runtime facade: locates/launches EngineHost per start, streams live targets.
        services.AddSingleton<IRuntimeControlService>(provider => new RealRuntimeControlService(
            provider.GetRequiredService<ProfileRepository>(),
            provider.GetRequiredService<ICaptureProbe>(),
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<ISecretReferenceService>(),
            provider.GetRequiredService<IBoundCredentialStore>(),
            provider.GetRequiredService<RuntimeCapabilitiesService>(),
            provider.GetRequiredService<RuntimeStateStore>(),
            provider.GetRequiredService<RuntimeEventHub>(),
            options,
            provider.GetRequiredService<AppStatusLog>(),
            provider.GetRequiredService<CustomRestAdapterStore>(),
            provider.GetRequiredService<LocalModelManagementService>()));

        return services;
    }

    /// <summary>
    /// Builds the real graph used at startup. Any registration or construction failure (including a
    /// database that cannot be opened) propagates so the caller can open a local recovery window.
    /// </summary>
    public static ServiceProvider BuildReal(AppDataOptions options, ResourceTextLookup text)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(text);
        ServiceCollection services = new();
        services.AddRuntimeState();
        services.AddRealPresentationServices(options, text);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }
}

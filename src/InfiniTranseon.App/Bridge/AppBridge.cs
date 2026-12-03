using System.Globalization;
using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.App.State;
using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Translation.Local;
using Windows.Graphics.Imaging;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace InfiniTranseon.App.Bridge;

/// <summary>What the bridge needs from the window that hosts the page.</summary>
public interface IAppHost
{
    /// <summary>Posts an event envelope to the page; callable from any thread.</summary>
    void Post(string eventJson);

    void ApplyUiLanguage(string language);

    void ApplyHotkeys(IReadOnlyList<AppHotkeyBinding> bindings);

    void HideToTray();

    void Exit();

    /// <summary>Starts the verified installer. Returns false (after recording why) when it could not.</summary>
    bool LaunchInstaller(string installerPath);

    /// <summary>Shows the system open-file dialog; null when the user cancelled.</summary>
    Task<string?> PickOpenFileAsync(IReadOnlyList<string> extensions);

    /// <summary>Shows the system save-file dialog; null when the user cancelled.</summary>
    Task<string?> PickSaveFileAsync(string suggestedName, string extension, string typeLabel);
}

/// <summary>
/// The page's view of the application: every protocol method is a thin mapping onto an existing
/// service, and service events are forwarded as protocol events. API keys only ever travel from the
/// page into the credential store; nothing here sends a secret back.
/// </summary>
public sealed class AppBridge : IStartupUpdateDialog
{
    private const int SnapshotLongEdge = 1600;
    private const int ThumbnailLongEdge = 320;

    private readonly AppBridgeServices _s;
    private readonly IAppHost _host;
    private readonly string _appVersion;
    private TaskCompletionSource<bool>? _pendingUpdateAnswer;
    private CancellationTokenSource? _modelOperation;
    private Task? _startupUpdate;
    private Guid _activeProfileId;
    private string? _activeProfileName;

    public AppBridge(AppBridgeServices services, IAppHost host, string appVersion)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(host);
        _s = services;
        _host = host;
        _appVersion = appVersion;
        _s.Runtime.StatusChanged += (_, _) => PublishRuntimeState();
        _s.Runtime.TargetsChanged += (_, _) => PublishRuntimeState();
        _s.Updates.Changed += (_, _) => _host.Post(BridgeDispatcher.Event("update.state", UpdateState()));
    }

    public void Register(BridgeDispatcher d)
    {
        d.Register("app.hello", HelloAsync);
        d.Register<CloseChoiceParams, object?>("app.closeChoice", CloseChoiceAsync);
        d.Register("settings.get", SettingsAsync);
        d.Register<SettingsPatch, SettingsDto>("settings.update", UpdateSettingsAsync);
        d.Register("languages.list", LanguagesAsync);
        d.Register("targets.list", TargetsAsync);
        d.Register<TargetParams, SnapshotDto>("targets.snapshot", (p, ct) => SnapshotAsync(p.TargetId, SnapshotLongEdge, ct));
        d.Register<TargetParams, SnapshotDto>("targets.thumbnail", (p, ct) => SnapshotAsync(p.TargetId, ThumbnailLongEdge, ct));
        d.Register<OcrTestParams, OcrTestDto>("ocr.test", TestOcrAsync);
        d.Register<OcrPlanParams, OcrPlanDto>("ocr.plan", OcrPlanAsync);
        d.Register("hotkeys.targets", HotkeyTargetsAsync);
        d.Register("providers.list", ProvidersAsync);
        d.Register<SetKeyParams, ProviderDto>("providers.setKey", SetKeyAsync);
        d.Register<ClearKeyParams, ProviderDto>("providers.clearKey", ClearKeyAsync);
        d.Register<ProviderTestParams, ProviderTestDto>("providers.test", TestProviderAsync);
        d.Register<ProviderConfigureParams, ProviderDto>("providers.configure", ConfigureProviderAsync);
        d.Register<AddCustomProviderParams, ProviderDto>("providers.addCustom", AddCustomProviderAsync);
        d.Register<ProviderIdParams, object?>("providers.remove", RemoveProviderAsync);
        d.Register("providers.importAdapter", ImportAdapterAsync);
        d.Register("models.list", ModelsAsync);
        d.Register<ModelParams, LocalModelsDto>("models.install", InstallModelAsync);
        d.Register<ModelParams, LocalModelsDto>("models.remove", RemoveModelAsync);
        d.Register<object?>("models.cancel", _ =>
        {
            CancelModelOperation();
            return Task.FromResult<object?>(null);
        });
        d.Register("profiles.list", ProfilesAsync);
        d.Register<QuickProfileParams, ProfileIdDto>("profiles.saveQuick", SaveQuickAsync);
        d.Register<ProfileIdDto, object?>("profiles.delete", async (p, ct) =>
        {
            await _s.Profiles.DeleteAsync(ParseId(p.ProfileId), ct).ConfigureAwait(true);
            return null;
        });
        d.Register<ProfileIdDto, ProfileSettingsDto>("profiles.get", (p, ct) => ProfileSettingsAsync(ParseId(p.ProfileId), ct));
        d.Register<ProfileSettingsDto, ProfileSettingsDto>("profiles.update", UpdateProfileAsync);
        d.Register<ProfileIdDto, SavedDto>("profiles.export", async (p, ct) =>
        {
            Guid profileId = ParseId(p.ProfileId);
            string name = (await _s.Profiles.LoadForEditAsync(profileId, ct).ConfigureAwait(true))?.Name ?? "profile";
            return await SaveToFileAsync(name, ".itrprofile", "Infini-Transeon profile",
                (stream, token) => _s.Profiles.ExportAsync(profileId, stream, token), ct).ConfigureAwait(true);
        });
        d.Register("profiles.import", async ct =>
        {
            string? path = await _host.PickOpenFileAsync([".itrprofile", ".zip"]).ConfigureAwait(true);
            if (path is null)
                return new ImportedProfileDto(null);
            await using FileStream stream = File.OpenRead(path);
            return new ImportedProfileDto((await _s.Profiles.ImportAsync(stream, ct).ConfigureAwait(true)).ToString());
        });
        d.Register("runtime.state", _ => Task.FromResult(RuntimeState()));
        d.Register<ProfileIdDto, RuntimeStateDto>("runtime.start", StartAsync);
        d.Register("runtime.stop", async ct =>
        {
            await _s.Runtime.StopAsync(ct).ConfigureAwait(true);
            return RuntimeState();
        });
        d.Register<PausedParams, RuntimeStateDto>("runtime.setPaused", async (p, ct) =>
        {
            await _s.Runtime.SetPausedAsync(p.Paused, ct).ConfigureAwait(true);
            return RuntimeState();
        });
        d.Register<VisibleParams, RuntimeStateDto>("runtime.setOverlayVisible", async (p, ct) =>
        {
            await _s.Runtime.SetOverlayVisibleAsync(p.Visible, ct).ConfigureAwait(true);
            return RuntimeState();
        });
        d.Register<object?>("runtime.translateNow", async ct =>
        {
            await _s.Runtime.RequestManualOcrAsync(ct).ConfigureAwait(true);
            return null;
        });
        d.Register<object?>("runtime.dismiss", async ct =>
        {
            await _s.Runtime.DismissOnDemandAsync(ct).ConfigureAwait(true);
            return null;
        });
        d.Register("runtime.toggleHistoryPanel", async ct =>
            new VisibleDto(await _s.Runtime.ToggleHistoryPanelAsync(ct).ConfigureAwait(true)));
        d.Register("runtime.replaySpeech", async ct =>
            new SpokenDto(await _s.Runtime.ReplaySpeechAsync(ct).ConfigureAwait(true)));
        d.Register<ProfileIdDto, IReadOnlyList<HistoryItemDto>>("history.list", HistoryAsync);
        d.Register<ProfileIdDto, GlossaryViewDto>("glossary.get", async (p, ct) =>
            ToDto(await _s.Glossary.GetAsync(ParseId(p.ProfileId), ct).ConfigureAwait(true)));
        d.Register<GlossaryUpsertParams, GlossaryViewDto>("glossary.upsert", async (p, ct) =>
            ToDto(await _s.Glossary.UpsertAsync(
                ParseId(p.ProfileId),
                ToEntry(p.Entry.Source, p.Entry.Target, p.Entry.Notes),
                p.Replacing,
                ct).ConfigureAwait(true)));
        d.Register<GlossarySourceParams, GlossaryViewDto>("glossary.remove", async (p, ct) =>
            ToDto(await _s.Glossary.RemoveAsync(ParseId(p.ProfileId), p.Source, ct).ConfigureAwait(true)));
        d.Register<ProfileIdDto, GlossaryViewDto>("glossary.suggest", async (p, ct) =>
            ToDto(await _s.Glossary.SuggestAsync(ParseId(p.ProfileId), ct).ConfigureAwait(true)));
        d.Register<GlossaryAcceptParams, GlossaryViewDto>("glossary.accept", async (p, ct) =>
            ToDto(await _s.Glossary.AcceptSuggestionAsync(
                ParseId(p.ProfileId), ToEntry(p.Source, p.Target, string.Empty), ct).ConfigureAwait(true)));
        d.Register<GlossarySourceParams, GlossaryViewDto>("glossary.reject", async (p, ct) =>
            ToDto(await _s.Glossary.RejectSuggestionAsync(ParseId(p.ProfileId), p.Source, ct).ConfigureAwait(true)));
        d.Register<ProfileIdDto, GlossaryViewDto?>("glossary.import", async (p, ct) =>
        {
            string? path = await _host.PickOpenFileAsync([".itrglossary"]).ConfigureAwait(true);
            if (path is null)
                return null;
            await using FileStream stream = File.OpenRead(path);
            return ToDto(await _s.Glossary.ImportAsync(ParseId(p.ProfileId), stream, ct).ConfigureAwait(true));
        });
        d.Register<ProfileIdDto, SavedDto>("glossary.export", (p, ct) =>
            SaveToFileAsync("glossary", ".itrglossary", "Infini-Transeon glossary",
                (stream, token) => _s.Glossary.ExportAsync(ParseId(p.ProfileId), stream, token), ct));
        d.Register<StylePromptSaveParams, GlossaryViewDto>("glossary.savePrompt", async (p, ct) =>
            ToDto(await _s.Glossary.SaveStylePromptAsync(ParseId(p.ProfileId), p.Name, p.Template, ct).ConfigureAwait(true)));
        d.Register<StylePromptActivateParams, GlossaryViewDto>("glossary.activatePrompt", async (p, ct) =>
            ToDto(await _s.Glossary.ActivateStylePromptAsync(ParseId(p.ProfileId), p.Version, ct).ConfigureAwait(true)));
        d.Register("diagnostics.list", DiagnosticsAsync);
        d.Register("speech.voices", _ => Task.FromResult<IReadOnlyList<VoiceDto>>(
            [.. SpeechSynthesizer.AllVoices.Select(voice => new VoiceDto(voice.Id, voice.DisplayName, voice.Language))]));
        d.Register("update.state", _ => Task.FromResult(UpdateState()));
        d.Register("update.check", async ct =>
        {
            await _s.Updates.CheckAsync(explicitUserAction: true, mainUiVisible: true, ct).ConfigureAwait(true);
            return UpdateState();
        });
        d.Register<UpdateRespondParams, object?>("update.respond", (p, _) =>
        {
            _pendingUpdateAnswer?.TrySetResult(p.Accept);
            return Task.FromResult<object?>(null);
        });
        d.Register<object?>("update.install", async ct =>
        {
            await _s.Updates.DownloadInstallerAsync(userApproved: true, ct).ConfigureAwait(true);
            LaunchIfReady(_s.Updates.Snapshot);
            return null;
        });
    }

    /// <summary>Raised from the host when the window close button is pressed and the choice was never made.</summary>
    public void RequestCloseChoice() => _host.Post(BridgeDispatcher.Event("app.closeRequested", new EmptyParams()));

    public void OpenProfile(Guid profileId, bool start) =>
        _host.Post(BridgeDispatcher.Event("app.openProfile", new OpenProfileEvent(profileId.ToString(), start)));

    public async Task<bool> AskAsync(AppUpdateSnapshot update)
    {
        _pendingUpdateAnswer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Post(BridgeDispatcher.Event("update.prompt", ToDto(update)));
        return await _pendingUpdateAnswer.Task.ConfigureAwait(true);
    }

    // -- app / settings -------------------------------------------------------------------------

    private async Task<HelloDto> HelloAsync(CancellationToken cancellationToken)
    {
        SettingsDto settings = await SettingsAsync(cancellationToken).ConfigureAwait(true);
        // The page is listening now, so an update prompt raised by the startup check cannot be lost.
        if (settings.CheckUpdatesOnStartup)
            _startupUpdate ??= RunStartupUpdateAsync();
        return new HelloDto(BridgeProtocol.Version, _appVersion, settings);
    }

    private async Task RunStartupUpdateAsync()
    {
        // The update service records its own check and download failures; a failure never blocks
        // startup and nothing else happens this session after "Not now".
        StartupUpdateResult result = await new StartupUpdatePrompt(_s.Updates).RunAsync(this).ConfigureAwait(true);
        if (result.Outcome == StartupUpdateOutcome.ReadyToInstall)
            LaunchIfReady(result.Snapshot);
    }

    private void LaunchIfReady(AppUpdateSnapshot snapshot)
    {
        if (snapshot.Status == AppUpdateStatus.ReadyToInstall &&
            !string.IsNullOrWhiteSpace(snapshot.InstallerPath) &&
            _host.LaunchInstaller(snapshot.InstallerPath))
        {
            _host.Exit();
        }
    }

    private async Task<object?> CloseChoiceAsync(CloseChoiceParams choice, CancellationToken cancellationToken)
    {
        if (choice.Choice == "cancel")
            return null;
        bool toTray = choice.Choice == "tray";
        if (choice.Remember)
        {
            ApplicationSettings settings = await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
            await _s.Settings.UpdateAsync(
                settings with { CloseToTray = toTray, CloseToTrayConfirmed = true },
                cancellationToken).ConfigureAwait(true);
        }
        if (toTray) _host.HideToTray();
        else _host.Exit();
        return null;
    }

    private async Task<SettingsDto> SettingsAsync(CancellationToken cancellationToken)
    {
        ApplicationSettings settings = await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
        return new SettingsDto(
            settings.Theme,
            settings.UiLanguage,
            settings.CheckUpdatesOnStartup,
            settings.CloseToTray,
            settings.StrictOffline,
            settings.HistoryRetention,
            [.. settings.EffectiveHotkeys
                .Where(binding => binding.Action != AppHotkeyAction.RetranslateCurrent)
                .Select(binding => new HotkeyDto(
                    binding.Action.ToString(),
                    binding.Gesture,
                    binding.Enabled,
                    binding.Scope,
                    [.. binding.EffectiveSpecificTargets.Select(target =>
                        new HotkeyTargetRefDto(target.ProfileId.ToString(), target.ProfileTargetId.ToString()))]))],
            settings.OcrBackend);
    }

    private async Task<SettingsDto> UpdateSettingsAsync(SettingsPatch patch, CancellationToken cancellationToken)
    {
        ApplicationSettings current = await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
        IReadOnlyList<AppHotkeyBinding> hotkeys = current.EffectiveHotkeys;
        if (patch.Hotkeys is not null)
        {
            hotkeys = [.. hotkeys.Select(binding =>
                patch.Hotkeys.FirstOrDefault(edit => edit.Action == binding.Action.ToString()) is { } edit
                    ? HotkeyBindingRules.Normalize(binding with
                    {
                        Gesture = edit.Gesture.Trim(),
                        Enabled = edit.Enabled,
                        Scope = edit.Scope,
                        SpecificTargets = edit.Scope == AppHotkeyScope.SpecificTargetGroup
                            ? [.. (edit.Targets ?? []).Select(target =>
                                new AppHotkeyTargetReference(ParseId(target.ProfileId), ParseId(target.ProfileTargetId)))]
                            : [],
                    })
                    : binding)];
            foreach (AppHotkeyBinding binding in hotkeys)
            {
                if (binding.Enabled && !HotkeyGesture.TryParse(binding.Gesture, out _))
                    throw new BridgeException("hotkey.gesture.invalid", binding.Action.ToString());
                try
                {
                    HotkeyBindingRules.Validate(binding);
                }
                catch (ArgumentException)
                {
                    throw new BridgeException("hotkey.scope.invalid", binding.Action.ToString());
                }
            }
        }
        if (patch.UiLanguage is not null && patch.UiLanguage is not ("en-US" or "zh-CN"))
            throw new BridgeException("settings.uiLanguage.unsupported", patch.UiLanguage);

        ApplicationSettings updated = current with
        {
            Theme = patch.Theme ?? current.Theme,
            UiLanguage = patch.UiLanguage ?? current.UiLanguage,
            CloseToTray = patch.CloseToTray ?? current.CloseToTray,
            CloseToTrayConfirmed = patch.CloseToTray is null ? current.CloseToTrayConfirmed : true,
            StrictOffline = patch.StrictOffline ?? current.StrictOffline,
            HistoryRetention = patch.HistoryRetention ?? current.HistoryRetention,
            CheckUpdatesOnStartup = patch.CheckUpdatesOnStartup ?? current.CheckUpdatesOnStartup,
            Hotkeys = hotkeys,
            OcrBackend = patch.OcrBackend ?? current.OcrBackend,
        };
        await _s.Settings.UpdateAsync(updated, cancellationToken).ConfigureAwait(true);
        if (patch.UiLanguage is not null && patch.UiLanguage != current.UiLanguage)
            _host.ApplyUiLanguage(patch.UiLanguage);
        if (patch.Hotkeys is not null)
            _host.ApplyHotkeys(hotkeys);
        if (patch.StrictOffline is not null || patch.HistoryRetention is not null ||
            (patch.OcrBackend is not null && patch.OcrBackend != current.OcrBackend))
            await _s.Runtime.ApplySettingsAsync(cancellationToken).ConfigureAwait(true);
        return await SettingsAsync(cancellationToken).ConfigureAwait(true);
    }

    private async Task<LanguagesDto> LanguagesAsync(CancellationToken cancellationToken)
    {
        string ui = (await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true)).UiLanguage;
        static IReadOnlyList<LanguageDto> Map(IEnumerable<LanguageOption> options, string ui) =>
            [.. options.Select(option => new LanguageDto(option.Code, LanguageCatalog.DisplayNameFor(option.Code, ui)))];
        return new LanguagesDto(
            Map(LanguageCatalog.CreateSourceOptions(ui), ui),
            Map(LanguageCatalog.CreateTargetOptions(ui), ui));
    }

    // -- capture targets ------------------------------------------------------------------------

    // Listing windows and grabbing a frame (PrintWindow) are synchronous Win32 calls, tens of
    // milliseconds each; step 1 asks for a dozen thumbnails at once, so both run on the thread pool.
    private async Task<IReadOnlyList<CaptureProbeTarget>> ProbeAsync(CancellationToken cancellationToken) =>
        (await Task.Run(
            () => _s.Capture.ProbeAsync(new CaptureProbeRequest(NameFilter: null), cancellationToken).AsTask(),
            cancellationToken).ConfigureAwait(true)).Targets;

    private async Task<IReadOnlyList<CaptureTargetDto>> TargetsAsync(CancellationToken cancellationToken) =>
        [.. (await ProbeAsync(cancellationToken).ConfigureAwait(true)).Select(target => new CaptureTargetDto(
            target.TargetId.Value.ToString(),
            target.DisplayName,
            IsDisplay(target) ? "display" : "window",
            target.ProcessName,
            target.PixelWidth,
            target.PixelHeight,
            target.Capturable,
            target.ErrorCode))];

    private async Task<CaptureProbeTarget> FindTargetAsync(string targetId, CancellationToken cancellationToken)
    {
        Guid id = ParseId(targetId);
        return (await ProbeAsync(cancellationToken).ConfigureAwait(true))
            .FirstOrDefault(target => target.TargetId.Value == id)
            ?? throw new BridgeException("capture.target.notFound");
    }

    private async Task<StillFrameProbeResult> StillFrameAsync(string targetId, int longEdge, CancellationToken cancellationToken)
    {
        CaptureProbeTarget target = await FindTargetAsync(targetId, cancellationToken).ConfigureAwait(true);
        return await Task.Run(
            () => _s.StillFrames.CaptureAsync(
                new StillFrameProbeRequest(target.NativeHandle, target.Kind, longEdge),
                cancellationToken).AsTask(),
            cancellationToken).ConfigureAwait(true);
    }

    private async Task<SnapshotDto> SnapshotAsync(string targetId, int longEdge, CancellationToken cancellationToken)
    {
        StillFrameProbeResult frame = await StillFrameAsync(targetId, longEdge, cancellationToken).ConfigureAwait(true);
        byte[] png = await EncodePngAsync(frame.BgraPixels, frame.PixelWidth, frame.PixelHeight).ConfigureAwait(true);
        return new SnapshotDto("data:image/png;base64," + Convert.ToBase64String(png), frame.PixelWidth, frame.PixelHeight);
    }

    /// <summary>
    /// Reads the area once with the same OCR the runtime uses, on a still frame taken now. With
    /// "auto" the engine follows Windows' display languages, so the language that actually ran is
    /// returned beside the text.
    /// </summary>
    private async Task<OcrTestDto> TestOcrAsync(OcrTestParams parameters, CancellationToken cancellationToken)
    {
        StillFrameProbeResult frame = await StillFrameAsync(parameters.TargetId, SnapshotLongEdge, cancellationToken)
            .ConfigureAwait(true);
        RectDto r = parameters.Region;
        int x = (int)Math.Clamp(r.X * frame.PixelWidth, 0, frame.PixelWidth - 1);
        int y = (int)Math.Clamp(r.Y * frame.PixelHeight, 0, frame.PixelHeight - 1);
        int width = (int)Math.Clamp(r.Width * frame.PixelWidth, 1, frame.PixelWidth - x);
        int height = (int)Math.Clamp(r.Height * frame.PixelHeight, 1, frame.PixelHeight - y);
        var pixels = new byte[checked(width * height * 4)];
        for (int row = 0; row < height; row++)
            Array.Copy(frame.BgraPixels, ((y + row) * frame.PixelWidth + x) * 4, pixels, row * width * 4, width * 4);
        byte[] png = await EncodePngAsync(pixels, width, height).ConfigureAwait(true);
        // Choosing the recognizer looks up which models are installed, which checks their files and
        // reads a changed one in full: that check runs on the thread pool first.
        await _s.Models.GetSnapshotAsync(cancellationToken).ConfigureAwait(true);
        OcrProbeResult result = await _s.Ocr.RecognizeAsync(
            new OcrProbeRequest(new RegionId(Guid.NewGuid()), width, height, png, parameters.SourceLanguage),
            cancellationToken).ConfigureAwait(true);
        return new OcrTestDto(result.Text, result.Latency.TotalMilliseconds, result.LanguageTag);
    }

    private static async Task<byte[]> EncodePngAsync(byte[] bgraPixels, int width, int height)
    {
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)width,
            (uint)height,
            96,
            96,
            bgraPixels);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static bool IsDisplay(CaptureProbeTarget target) =>
        target.Kind.Equals("Monitor", StringComparison.OrdinalIgnoreCase) ||
        target.Kind.Equals("Display", StringComparison.OrdinalIgnoreCase);

    // -- providers ------------------------------------------------------------------------------

    private async Task<IReadOnlyList<ProviderDto>> ProvidersAsync(CancellationToken cancellationToken) =>
        [.. (await _s.Settings.GetProvidersAsync(cancellationToken).ConfigureAwait(true))
            .Where(row => row.IsTranslationProvider || row.AcceptsImageInput || (row.IsOcrProvider && !row.IsLocalModel))
            .Select(ToDto)];

    private async Task<ProviderDto> ProviderAsync(string providerId, CancellationToken cancellationToken) =>
        (await ProvidersAsync(cancellationToken).ConfigureAwait(true))
            .FirstOrDefault(provider => provider.Id == providerId)
        ?? throw new BridgeException("provider.notFound", providerId);

    private async Task<ProviderDto> SetKeyAsync(SetKeyParams parameters, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parameters.Secret))
            throw new BridgeException("provider.credential.empty");
        string secret = parameters.Secret.Trim();
        if (parameters.ReferenceId is null)
            await _s.Secrets.SetSecretAsync(parameters.ProviderId, secret, cancellationToken).ConfigureAwait(true);
        else
            await _s.Secrets.SetSecretAsync(parameters.ProviderId, parameters.ReferenceId, secret, cancellationToken).ConfigureAwait(true);
        return await ProviderAsync(parameters.ProviderId, cancellationToken).ConfigureAwait(true);
    }

    private async Task<ProviderDto> ClearKeyAsync(ClearKeyParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.ReferenceId is null)
            await _s.Secrets.ClearSecretAsync(parameters.ProviderId, cancellationToken).ConfigureAwait(true);
        else
            await _s.Secrets.ClearSecretAsync(parameters.ProviderId, parameters.ReferenceId, cancellationToken).ConfigureAwait(true);
        return await ProviderAsync(parameters.ProviderId, cancellationToken).ConfigureAwait(true);
    }

    private async Task<ProviderTestDto> TestProviderAsync(ProviderTestParams parameters, CancellationToken cancellationToken)
    {
        const string sampleText = "Hello, adventurer.";
        TranslationProbeResult result = await _s.Translation.TranslateAsync(
            new TranslationProbeRequest(
                sampleText,
                "en",
                parameters.TargetLanguage,
                Context: null,
                ProviderId: parameters.ProviderId),
            cancellationToken).ConfigureAwait(true);
        return result.ErrorCode is null
            ? new ProviderTestDto(true, result.Text, result.Latency.TotalMilliseconds, null)
            : new ProviderTestDto(false, null, null, result.ErrorCode);
    }

    private static ProviderDto ToDto(ProviderRow row) => new(
        row.Id,
        row.Name,
        row.IsLocalModel ? "local" : row.IsCustom ? "custom" : "cloud",
        row.IsReady,
        row.IsSelectable,
        row.IsTranslationProvider,
        row.AcceptsImageInput,
        [.. row.Credentials.Select(field => new CredentialDto(field.ReferenceId, field.DisplayName, field.IsPresent))],
        row.RequiresEndpoint,
        row.Endpoint,
        row.DefaultEndpoint,
        row.CanOverrideEndpoint,
        row.Model,
        row.DefaultModel,
        row.CanOverrideModel,
        row.ReasoningEffort,
        row.CanOverrideReasoningEffort,
        row.IsOcrProvider,
        row.ModelId,
        row.ModelVersion);

    private async Task<ProviderDto> ConfigureProviderAsync(ProviderConfigureParams parameters, CancellationToken cancellationToken)
    {
        await _s.Settings.ConfigureProviderAsync(
            parameters.ProviderId,
            parameters.Endpoint,
            parameters.Model,
            parameters.ReasoningEffort,
            parameters.ApiKey,
            cancellationToken).ConfigureAwait(true);
        await _s.Runtime.ApplySettingsAsync(cancellationToken).ConfigureAwait(true);
        return await ProviderAsync(parameters.ProviderId, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Adds an OpenAI-compatible service and stores its key; a key that cannot be stored removes it again.</summary>
    private async Task<ProviderDto> AddCustomProviderAsync(AddCustomProviderParams parameters, CancellationToken cancellationToken)
    {
        string name = parameters.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 80 || name.Any(char.IsControl))
            throw new BridgeException("provider.name.invalid");
        if (!RealSettingsService.TryNormalizeEndpoint(parameters.Endpoint, allowLoopbackHttp: true, out Uri endpoint))
            throw new BridgeException("provider.endpoint.invalid");
        if (!RealSettingsService.TryNormalizeModel(parameters.Model, out string model))
            throw new BridgeException("provider.model.invalid");
        if (string.IsNullOrWhiteSpace(parameters.ApiKey))
            throw new BridgeException("provider.credential.empty");
        ProviderRow row = await _s.Settings.AddOpenAiCompatibleProviderAsync(
            name, endpoint, model, parameters.ReasoningEffort, cancellationToken).ConfigureAwait(true);
        try
        {
            foreach (ProviderCredentialField credential in row.Credentials)
                await _s.Secrets.SetSecretAsync(row.Id, credential.ReferenceId, parameters.ApiKey.Trim(), cancellationToken)
                    .ConfigureAwait(true);
        }
        catch
        {
            await _s.Settings.RemoveCustomProviderAsync(row.Id, CancellationToken.None).ConfigureAwait(true);
            throw;
        }
        await _s.Runtime.ApplySettingsAsync(cancellationToken).ConfigureAwait(true);
        return await ProviderAsync(row.Id, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Removes a user-added service together with the keys stored for it.</summary>
    private async Task<object?> RemoveProviderAsync(ProviderIdParams parameters, CancellationToken cancellationToken)
    {
        ProviderRow row = (await _s.Settings.GetProvidersAsync(cancellationToken).ConfigureAwait(true))
            .FirstOrDefault(provider => provider.Id == parameters.ProviderId && provider.IsCustom)
            ?? throw new BridgeException("provider.notFound", parameters.ProviderId);
        foreach (ProviderCredentialField credential in row.Credentials.Where(credential => credential.IsPresent))
            await _s.Secrets.ClearSecretAsync(row.Id, credential.ReferenceId, cancellationToken).ConfigureAwait(true);
        await _s.Settings.RemoveCustomProviderAsync(row.Id, cancellationToken).ConfigureAwait(true);
        await _s.Runtime.ApplySettingsAsync(cancellationToken).ConfigureAwait(true);
        return null;
    }

    private async Task<ImportedProviderDto> ImportAdapterAsync(CancellationToken cancellationToken)
    {
        string? path = await _host.PickOpenFileAsync([".json"]).ConfigureAwait(true);
        if (path is null)
            return new ImportedProviderDto(null);
        ProviderRow row;
        await using (FileStream stream = File.OpenRead(path))
            row = await _s.Settings.ImportRestAdapterAsync(stream, cancellationToken).ConfigureAwait(true);
        await _s.Runtime.ApplySettingsAsync(cancellationToken).ConfigureAwait(true);
        return new ImportedProviderDto(await ProviderAsync(row.Id, cancellationToken).ConfigureAwait(true));
    }

    // -- local models ---------------------------------------------------------------------------

    // Read on the thread pool: the settings read waits on the disk, which the first file check after
    // a model changed keeps busy reading gigabytes.
    private Task<LocalModelsDto> ModelsAsync(CancellationToken cancellationToken) =>
        Task.Run(() => LocalModelsAsync(cancellationToken), cancellationToken);

    private async Task<LocalModelsDto> LocalModelsAsync(CancellationToken cancellationToken)
    {
        bool strictOffline = (await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false)).StrictOffline;
        LocalModelCatalogView catalog = _s.Models.GetSnapshot();
        return new LocalModelsDto(
            catalog.State,
            catalog.Problem,
            strictOffline,
            [.. catalog.Packages.Select(model => ToDto(model, strictOffline))]);
    }

    private static LocalModelDto ToDto(LocalModelPackageView model, bool strictOffline) => new(
        model.ModelId,
        model.Version,
        model.DisplayName,
        LocalModelRuntimeAvailability.IsOcr(model.Runtime) ? "ocr" : "translation",
        model.State,
        model.DownloadBytes,
        model.LicenseSpdx,
        model.Runtime,
        model.SourceLanguages,
        model.TargetLanguages,
        model.State == LocalModelInstallState.NotInstalled && !strictOffline,
        model.State != LocalModelInstallState.NotInstalled)
    {
        Tier = model.Tier,
        PrefersGpu = model.PrefersGpu,
    };

    /// <summary>
    /// The local recognition for a language at a tier — the saved choice unless the page asks about
    /// another — with, for PP-OCR, the catalog packages it needs, so step 3 can show each tier's size
    /// and download the chosen one. Fast is Windows; balanced is PP-OCRv6 small on the CPU; accurate
    /// is PaddleOCR-VL on the GPU over PP-OCRv6 small detection, and the default when the user never
    /// chose. "auto" always reads with Windows, as the runtime does.
    /// </summary>
    private async Task<OcrPlanDto> OcrPlanAsync(OcrPlanParams parameters, CancellationToken cancellationToken)
    {
        ApplicationSettings settings = await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
        // Which models are installed is known only after their files are checked, which reads them
        // in full once after they change: never on the UI thread.
        return await Task.Run(() => OcrPlan(parameters, settings), cancellationToken).ConfigureAwait(true);
    }

    private OcrPlanDto OcrPlan(OcrPlanParams parameters, ApplicationSettings settings)
    {
        string language = parameters.SourceLanguage;
        bool automaticLanguage = string.IsNullOrWhiteSpace(language) || language == LanguageCatalog.AutoDetectCode;
        string tier = parameters.Tier ?? settings.OcrBackend switch
        {
            AppOcrBackend.Windows => "fast",
            AppOcrBackend.Local => "balanced",
            AppOcrBackend.LocalAccurate => "accurate",
            // Never chosen: the runtime's automatic rule, with only the GPU checked, so the accurate
            // tier's packages are offered before they are installed and never without a GPU.
            _ => OcrRuntimeBackendResolver.Route(
                    Core.Settings.OcrBackendPreference.Automatic, _s.OcrLanguages, language,
                    _ => EngineRuntimeComposition.HasUsableGpu() ? null : PaddleOcrUnavailableException.VisionNoGpuCode) switch
                {
                    { Backend: RuntimeOcrBackend.Windows } => "fast",
                    { Tier: PaddleOcrTier.Accurate } => "accurate",
                    _ => "balanced",
                },
        };
        if (tier is not ("fast" or "balanced" or "accurate"))
            throw new BridgeException("ocr.tier.unsupported", tier);
        if (tier == "fast" || automaticLanguage)
        {
            if (automaticLanguage)
                return new OcrPlanDto("windows", null, [], tier);
            OcrLanguageStatus status = _s.OcrLanguages.StatusFor(language);
            return status.Source == OcrLanguageSource.WindowsRecognizer
                ? new OcrPlanDto("windows", status.RecognizerTag, [], tier)
                : new OcrPlanDto("none", null, [], tier);
        }
        if (ManagedPaddleOcrModelCatalog.PackageIdsFor(
                tier == "accurate" ? PaddleOcrTier.Accurate : PaddleOcrTier.Balanced, language) is not { } needed)
            return new OcrPlanDto("none", null, [], tier);
        IReadOnlyList<LocalModelPackageView> packages = _s.Models.GetSnapshot().Packages;
        LocalModelDto[] models =
        [
            .. needed
                .Select(id => packages.FirstOrDefault(model =>
                    model.ModelId == id && model.State != LocalModelInstallState.Uncatalogued))
                .OfType<LocalModelPackageView>()
                .Select(model => ToDto(model, settings.StrictOffline)),
        ];
        return new OcrPlanDto(models.Length == needed.Count ? "ppocr" : "none", null, models, tier);
    }
    /// <summary>
    /// Downloads and verifies one package. The page asks first (size and licence); progress is sent
    /// as models.progress at most ten times a second; models.cancel stops it.
    /// </summary>
    private async Task<LocalModelsDto> InstallModelAsync(ModelParams parameters, CancellationToken cancellationToken)
    {
        bool strictOffline = (await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true)).StrictOffline;
        await RunModelOperationAsync(async token =>
        {
            long lastPost = 0;
            var progress = new Progress<LocalModelOperationProgress>(value =>
            {
                long now = Environment.TickCount64;
                if (now - lastPost < 100 && value.CompletedFiles < value.TotalFiles)
                    return;
                lastPost = now;
                _host.Post(BridgeDispatcher.Event("models.progress", new ModelProgressDto(
                    value.ModelId,
                    value.Version,
                    value.RelativePath,
                    value.CompletedFiles,
                    value.TotalFiles,
                    value.BytesReceived,
                    value.TotalBytes)));
            });
            try
            {
                await _s.Models.InstallAsync(
                    parameters.ModelId, parameters.Version, userApproved: true, strictOffline, progress, token)
                    .ConfigureAwait(true);
            }
            catch (Exception exception) when (IsUnreachable(exception, token))
            {
                // Packages come only from the origins the signed catalog names (Hugging Face); there is
                // no mirror, so the page says which host could not be reached.
                throw new BridgeException("model.download.unreachable", exception.Message);
            }
        }, cancellationToken).ConfigureAwait(true);
        return await ModelsAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A connection, DNS, TLS, HTTP status or timeout failure, as opposed to a cancel or a local fault.</summary>
    private static bool IsUnreachable(Exception exception, CancellationToken token) => exception switch
    {
        HttpRequestException => true,
        OperationCanceledException => !token.IsCancellationRequested,
        IOException { InnerException: System.Net.Sockets.SocketException or HttpIOException } => true,
        _ => false,
    };

    private async Task<LocalModelsDto> RemoveModelAsync(ModelParams parameters, CancellationToken cancellationToken)
    {
        await RunModelOperationAsync(
            token => _s.Models.RemoveAsync(parameters.ModelId, parameters.Version, userConfirmed: true, token).AsTask(),
            cancellationToken).ConfigureAwait(true);
        return await ModelsAsync(cancellationToken).ConfigureAwait(true);
    }

    private async Task RunModelOperationAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (Interlocked.CompareExchange(ref _modelOperation, cancellation, null) is not null)
            throw new BridgeException("model.operation.busy");
        try
        {
            await operation(cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BridgeException("model.operation.cancelled");
        }
        finally
        {
            Interlocked.CompareExchange(ref _modelOperation, null, cancellation);
        }
    }

    private void CancelModelOperation()
    {
        try
        {
            Volatile.Read(ref _modelOperation)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The operation finished between the read and the cancel.
        }
    }

    // -- files ----------------------------------------------------------------------------------

    private async Task<SavedDto> SaveToFileAsync(
        string suggestedName,
        string extension,
        string typeLabel,
        Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        string safeName = string.Concat(suggestedName.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim();
        string? path = await _host.PickSaveFileAsync(
            safeName.Length == 0 ? "export" : safeName, extension, typeLabel).ConfigureAwait(true);
        if (path is null)
            return new SavedDto(false);
        await using (FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None))
            await write(stream, cancellationToken).ConfigureAwait(true);
        return new SavedDto(true);
    }

    // -- hotkeys --------------------------------------------------------------------------------

    private async Task<IReadOnlyList<HotkeyTargetDto>> HotkeyTargetsAsync(CancellationToken cancellationToken) =>
        [.. (await _s.ProfileTargets.GetTargetsAsync(cancellationToken).ConfigureAwait(true)).Select(entry =>
            new HotkeyTargetDto(
                entry.ProfileId.ToString(),
                entry.ProfileTargetId.ToString(),
                entry.ProfileName,
                entry.TargetName))];

    // -- profiles -------------------------------------------------------------------------------

    // The profile store answers synchronously (SQLite), a few milliseconds per profile: the page asks
    // for this list as it opens, so it is read on the thread pool.
    private Task<IReadOnlyList<ProfileSummaryDto>> ProfilesAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ProfileSummariesAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ProfileSummaryDto>> ProfileSummariesAsync(CancellationToken cancellationToken)
    {
        var summaries = new List<ProfileSummaryDto>();
        foreach (ProfileCard card in await _s.Profiles.GetProfilesAsync(cancellationToken).ConfigureAwait(false))
        {
            ProfileEditModel? edit = await _s.Profiles.LoadForEditAsync(card.ProfileId, cancellationToken).ConfigureAwait(false);
            summaries.Add(new ProfileSummaryDto(
                card.ProfileId.ToString(),
                card.Name,
                edit?.TargetName ?? card.TargetDescription,
                card.MatchState == ProfileTargetMatchState.Matched,
                card.TargetProbeId == Guid.Empty ? null : card.TargetProbeId.ToString(),
                edit?.SourceLanguage ?? LanguageCatalog.AutoDetectCode,
                edit?.TargetLanguage ?? string.Empty,
                edit?.TranslationProviderId ?? string.Empty,
                card.RegionCount));
        }
        return summaries;
    }

    /// <summary>
    /// The main flow's save: one window, its areas (or the whole window), one translation service.
    /// Saving an existing profile keeps its identity and rebinds it to the chosen window; the areas
    /// drawn now replace the previous ones.
    /// </summary>
    private async Task<ProfileIdDto> SaveQuickAsync(QuickProfileParams parameters, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parameters.Name))
            throw new BridgeException("profile.nameRequired");
        if (string.IsNullOrWhiteSpace(parameters.ProviderId))
            throw new BridgeException("profile.providerRequired");
        CaptureProbeTarget target = await FindTargetAsync(parameters.TargetId, cancellationToken).ConfigureAwait(true);
        if (!target.Capturable)
            throw new BridgeException(target.ErrorCode ?? "capture.target.notCapturable");

        Guid profileId = parameters.ProfileId is null ? Guid.Empty : ParseId(parameters.ProfileId);
        ProfileEditModel? existing = profileId == Guid.Empty
            ? null
            : await _s.Profiles.LoadForEditAsync(profileId, cancellationToken).ConfigureAwait(true);
        RegionTriggerMode trigger = parameters.TriggerMode == "onHotkey"
            ? RegionTriggerMode.OnHotkey
            : RegionTriggerMode.Continuous;
        IReadOnlyList<RectDto> rects = parameters.Regions.Count == 0 ? [new RectDto(0, 0, 1, 1)] : parameters.Regions;
        ProfileRegionDraft[] regions =
        [
            .. rects.Select((rect, index) =>
            {
                double x = Math.Clamp(rect.X, 0, 1);
                double y = Math.Clamp(rect.Y, 0, 1);
                return new ProfileRegionDraft(
                    rects.Count == 1 ? "Text" : $"Text {index + 1}",
                    RegionPriorityLevel.P0,
                    Guid.Empty,
                    x,
                    y,
                    Math.Clamp(rect.Width, 0.001, 1 - x),
                    Math.Clamp(rect.Height, 0.001, 1 - y),
                    RegionContextRole.None,
                    trigger);
            }),
        ];
        Guid profileTargetId = existing?.TargetId is Guid kept && kept != Guid.Empty ? kept : target.TargetId.Value;
        var captureTarget = new ProfileCaptureTargetDraft(
            profileTargetId,
            target.DisplayName,
            IsDisplay(target) ? "Display" : target.Kind,
            $"{target.PixelWidth}×{target.PixelHeight} · {target.Dpi}dpi");
        Guid saved = await _s.Profiles.SaveAsync(new ProfileEditModel(
            profileId,
            parameters.Name.Trim(),
            parameters.SourceLanguage,
            parameters.TargetLanguage,
            captureTarget.TargetId,
            captureTarget.Name,
            captureTarget.Kind,
            captureTarget.Resolution,
            parameters.ProviderId,
            regions,
            null,
            [captureTarget],
            string.IsNullOrWhiteSpace(parameters.OcrProviderId) ? null : parameters.OcrProviderId), cancellationToken).ConfigureAwait(true);
        return new ProfileIdDto(saved.ToString());
    }

    private async Task<ProfileSettingsDto> ProfileSettingsAsync(Guid profileId, CancellationToken cancellationToken)
    {
        WorkbenchProfileDraft draft = await _s.Workbench.LoadAsync(profileId, cancellationToken).ConfigureAwait(true)
            ?? throw new BridgeException("profile.notFound");
        return new ProfileSettingsDto(
            draft.ProfileId.ToString(),
            draft.Name,
            draft.SourceLanguage,
            draft.TargetLanguage,
            draft.GameName,
            draft.GameDescription,
            draft.HistoryEnabled,
            draft.HistoryPanelEntryCount,
            draft.SpeechEnabled,
            draft.SpeechVoiceId,
            [.. draft.EffectiveTranslationGroups.Select(group =>
                new TranslationGroupDto(group.TranslationGroupId.ToString(), group.Name))],
            ActiveGroupOf(draft).ToString(),
            [.. draft.Targets.Select(target => new TargetSettingsDto(
                target.TargetId.ToString(),
                target.Name,
                [.. target.Regions.Select(region => ToDto(region, draft.ActiveTranslationGroupId))]))]);
    }

    private static Guid ActiveGroupOf(WorkbenchProfileDraft draft) =>
        draft.ActiveTranslationGroupId != Guid.Empty
            ? draft.ActiveTranslationGroupId
            : draft.EffectiveTranslationGroups[0].TranslationGroupId;

    private static ChannelDto ToDto(WorkbenchChannelDraft channel) => new(
        channel.ChannelId.ToString(),
        (channel.TranslationGroupId == Guid.Empty ? ProfileDocument.DefaultTranslationGroupId : channel.TranslationGroupId)
            .ToString(),
        channel.ProviderId,
        channel.Label,
        channel.Enabled,
        channel.EffectiveRefinementProviderIds,
        channel.EffectiveFallbackProviderIds,
        channel.RetryCount,
        channel.AttemptTimeoutMilliseconds,
        channel.IncludeGameContext,
        channel.IncludeRecentContext,
        channel.MemoryCacheEnabled,
        channel.PersistentCacheEnabled);

    private static WorkbenchChannelDraft FromDto(ChannelDto channel, int order) => new(
        Guid.TryParse(channel.ChannelId, out Guid channelId) ? channelId : Guid.Empty,
        channel.ProviderId,
        string.IsNullOrWhiteSpace(channel.Label) ? channel.ProviderId : channel.Label.Trim(),
        channel.Enabled,
        order,
        [.. channel.RefinementProviderIds.Where(id => !string.IsNullOrWhiteSpace(id))],
        channel.AttemptTimeoutMs,
        channel.RetryCount,
        [.. channel.FallbackProviderIds.Where(id => !string.IsNullOrWhiteSpace(id))],
        channel.IncludeGameContext,
        channel.IncludeRecentContext,
        channel.MemoryCache,
        channel.PersistentCache,
        ParseId(channel.TranslationGroupId));

    private static RegionSettingsDto ToDto(WorkbenchRegionDraft region, Guid activeGroup) => new(
        region.RegionId.ToString(),
        region.Name,
        region.Enabled,
        region.X,
        region.Y,
        region.Width,
        region.Height,
        (int)region.Priority,
        region.RecognitionIntervalMilliseconds,
        region.TriggerMode == RegionTriggerMode.OnHotkey ? "onHotkey" : "continuous",
        region.TranslationEnabled,
        ActiveChannels(region, activeGroup).FirstOrDefault()?.ProviderId ?? string.Empty,
        region.OverlayMode,
        region.OverlayBackgroundMode,
        region.BlurRadius,
        region.BackgroundColor,
        region.OverlayOpacity,
        region.OutlineColor,
        region.OutlineWidth,
        region.PreferredFontSize,
        region.LockDegradation,
        region.VisionFallbackEnabled,
        region.VisionFallbackProviderId,
        region.VisionFallbackMinimumConfidence,
        [.. region.Channels.OrderBy(channel => channel.DisplayOrder).Select(ToDto)]);

    private static IEnumerable<WorkbenchChannelDraft> ActiveChannels(WorkbenchRegionDraft region, Guid activeGroup) =>
        region.Channels
            .Where(channel => channel.TranslationGroupId == activeGroup || channel.TranslationGroupId == Guid.Empty)
            .OrderBy(channel => channel.DisplayOrder);

    private async Task<ProfileSettingsDto> UpdateProfileAsync(ProfileSettingsDto edit, CancellationToken cancellationToken)
    {
        Guid profileId = ParseId(edit.ProfileId);
        WorkbenchProfileDraft draft = await _s.Workbench.LoadAsync(profileId, cancellationToken).ConfigureAwait(true)
            ?? throw new BridgeException("profile.notFound");
        var regionEdits = edit.Targets.SelectMany(target => target.Regions)
            .ToDictionary(region => ParseId(region.RegionId));
        WorkbenchTranslationGroupDraft[] groups = edit.TranslationGroups.Count == 0
            ? [.. draft.EffectiveTranslationGroups]
            : [.. edit.TranslationGroups.Select(group => new WorkbenchTranslationGroupDraft(ParseId(group.Id), group.Name))];
        Guid previousGroup = ActiveGroupOf(draft);
        Guid activeGroup = string.IsNullOrEmpty(edit.ActiveTranslationGroupId)
            ? previousGroup
            : ParseId(edit.ActiveTranslationGroupId);
        WorkbenchProfileDraft updated = draft with
        {
            TranslationGroups = groups,
            ActiveTranslationGroupId = activeGroup,
            Name = edit.Name.Trim(),
            SourceLanguage = edit.SourceLanguage,
            TargetLanguage = edit.TargetLanguage,
            GameName = edit.GameName,
            GameDescription = edit.GameDescription,
            HistoryEnabled = edit.HistoryEnabled,
            HistoryPanelEntryCount = edit.HistoryPanelEntryCount,
            SpeechEnabled = edit.SpeechEnabled,
            SpeechVoiceId = edit.SpeechVoiceId,
            Targets = [.. draft.Targets.Select(target => target with
            {
                Regions = [.. target.Regions.Select(region => regionEdits.TryGetValue(region.RegionId, out RegionSettingsDto? r)
                    ? Apply(region, r, previousGroup, activeGroup)
                    : region)],
            })],
        };
        await _s.Workbench.SaveAndApplyAsync(updated, cancellationToken).ConfigureAwait(true);
        return await ProfileSettingsAsync(profileId, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// The channel list the page sent replaces the area's channels. The simple "Service" choice is a
    /// shortcut for the first channel of the active group and is applied on top only when the page
    /// changed it, so an edit made in the channel list is not undone by the unchanged shortcut.
    /// </summary>
    private static WorkbenchRegionDraft Apply(
        WorkbenchRegionDraft region,
        RegionSettingsDto edit,
        Guid previousGroup,
        Guid activeGroup)
    {
        string? previousProvider = ActiveChannels(region, previousGroup).FirstOrDefault()?.ProviderId;
        WorkbenchChannelDraft[] channels = edit.Channels is null
            ? [.. region.Channels]
            : [.. edit.Channels.Select(FromDto)];
        WorkbenchChannelDraft? primary = ActiveChannels(region with { Channels = channels }, activeGroup).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(edit.ProviderId) && edit.ProviderId != previousProvider)
        {
            if (primary is null)
                channels = [.. channels, new WorkbenchChannelDraft(Guid.Empty, edit.ProviderId, edit.ProviderId, true, channels.Length, TranslationGroupId: activeGroup)];
            else
                channels = [.. channels.Select(channel => ReferenceEquals(channel, primary)
                    ? channel with { ProviderId = edit.ProviderId }
                    : channel)];
        }
        return region with
        {
            Name = edit.Name.Trim(),
            Enabled = edit.Enabled,
            X = edit.X,
            Y = edit.Y,
            Width = edit.Width,
            Height = edit.Height,
            Priority = (RegionPriorityLevel)Math.Clamp(edit.Priority, 0, 3),
            RecognitionIntervalMilliseconds = edit.IntervalMs,
            TriggerMode = edit.TriggerMode == "onHotkey" ? RegionTriggerMode.OnHotkey : RegionTriggerMode.Continuous,
            TranslationEnabled = edit.TranslationEnabled,
            Channels = channels,
            OverlayMode = edit.OverlayMode,
            OverlayBackgroundMode = edit.BackgroundMode,
            BlurRadius = edit.BlurRadius,
            BackgroundColor = edit.BackgroundColor,
            OverlayOpacity = edit.Opacity,
            OutlineColor = edit.OutlineColor,
            OutlineWidth = edit.OutlineWidth,
            PreferredFontSize = edit.PreferredFontSize,
            LockDegradation = edit.LockDegradation,
            VisionFallbackEnabled = edit.VisionFallbackEnabled,
            VisionFallbackProviderId = edit.VisionFallbackProviderId,
            VisionFallbackMinimumConfidence = edit.VisionFallbackMinimumConfidence,
        };
    }

    // -- runtime --------------------------------------------------------------------------------

    private async Task<RuntimeStateDto> StartAsync(ProfileIdDto parameters, CancellationToken cancellationToken)
    {
        Guid profileId = ParseId(parameters.ProfileId);
        IReadOnlyList<string> required =
            await _s.Profiles.GetRequiredProviderIdsAsync(profileId, cancellationToken).ConfigureAwait(true);
        IReadOnlyList<ProviderReadinessStatus> readiness = await ProfileProviderReadiness.EvaluateAsync(
            required,
            ProfileProviderReadiness.GetCatalog(_s.CustomAdapters),
            _s.Secrets,
            cancellationToken).ConfigureAwait(true);
        ProviderReadinessStatus[] notReady = [.. readiness.Where(status => !status.IsReady)];
        if (notReady.Length > 0)
            throw new BridgeException(
                "runtime.provider.notReady",
                string.Join(", ", notReady.Select(status => status.DisplayName)));

        if (_s.Runtime.Status is not (EngineRuntimeStatus.Stopped or EngineRuntimeStatus.Faulted or EngineRuntimeStatus.ExecutableNotFound))
            await _s.Runtime.StopAsync(cancellationToken).ConfigureAwait(true);
        _activeProfileId = profileId;
        _activeProfileName = (await _s.Profiles.LoadForEditAsync(profileId, cancellationToken).ConfigureAwait(true))?.Name;
        await _s.Runtime.StartAsync(profileId, cancellationToken).ConfigureAwait(true);
        return RuntimeState();
    }

    private RuntimeStateDto RuntimeState()
    {
        IRuntimeControlService runtime = _s.Runtime;
        string phase = runtime.Status switch
        {
            EngineRuntimeStatus.Running => "running",
            EngineRuntimeStatus.Locating or EngineRuntimeStatus.Starting or EngineRuntimeStatus.Restarting => "starting",
            EngineRuntimeStatus.Stopping => "stopping",
            EngineRuntimeStatus.Faulted or EngineRuntimeStatus.ExecutableNotFound => "faulted",
            _ => "stopped",
        };
        bool active = phase is "running" or "starting" or "stopping";
        string? errorCode = phase == "faulted"
            ? runtime.LastChange?.ErrorCode ?? (runtime.Status == EngineRuntimeStatus.ExecutableNotFound
                ? "engine.runtime.executableNotFound"
                : "engine.runtime.faulted")
            : null;
        return new RuntimeStateDto(
            phase,
            runtime.IsPaused,
            runtime.IsOverlayVisible,
            active && _activeProfileId != Guid.Empty ? _activeProfileId.ToString() : null,
            active ? runtime.GetRunningTargets().FirstOrDefault()?.ProfileName ?? _activeProfileName : null,
            errorCode,
            phase == "running" && runtime.IsTargetClosed,
            active && runtime.LocalModelsOnCpu,
            active ? runtime.LocalModelsError : null);
    }

    private void PublishRuntimeState() => _host.Post(BridgeDispatcher.Event("runtime.state", RuntimeState()));

    // -- history / glossary / diagnostics -------------------------------------------------------

    private async Task<IReadOnlyList<HistoryItemDto>> HistoryAsync(ProfileIdDto parameters, CancellationToken cancellationToken)
    {
        _s.History.SelectProfile(ParseId(parameters.ProfileId));
        return [.. (await _s.History.GetEventsAsync(cancellationToken).ConfigureAwait(true)).Select(item => new HistoryItemDto(
            item.SourceEventId == Guid.Empty ? Guid.NewGuid().ToString() : item.SourceEventId.ToString(),
            item.CapturedAtUtc == default ? item.Timestamp : item.CapturedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            item.SourceText,
            item.Region,
            [.. item.Channels.Select(channel => new HistoryTranslationDto(channel.ChannelLabel, channel.Provider, channel.Text))]))];
    }

    private static ProfileGlossaryEntry ToEntry(string source, string target, string notes) =>
        new(source.Trim(), target.Trim(), "profile", CaseSensitive: false, Protected: false, notes.Trim());

    private static GlossaryViewDto ToDto(GlossaryState state) => new(
        [.. state.Entries.Select(entry => new GlossaryEntryDto(entry.Source, entry.Target, entry.Notes))],
        [.. state.PendingSuggestions.Select(item => new GlossarySuggestionDto(item.Source, item.Kind.ToString(), item.Occurrences))],
        [.. state.StylePrompts.Select(prompt => new StylePromptDto(
            prompt.Version,
            prompt.Name,
            prompt.Template,
            prompt.CreatedAt.ToString("O", CultureInfo.InvariantCulture)))],
        state.ActiveStylePrompt);

    private async Task<IReadOnlyList<DiagnosticDto>> DiagnosticsAsync(CancellationToken cancellationToken)
    {
        IEnumerable<DiagnosticDto> logged = (await _s.Diagnostics.GetEventsAsync(cancellationToken).ConfigureAwait(true))
            .Select(item => new DiagnosticDto(
                item.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture),
                Severity(item.Severity),
                item.ErrorCode,
                _s.Text(StatusEventPresenter.MessageResourceKeyFor(item.MessageKey))));
        IEnumerable<DiagnosticDto> live = _s.RuntimeEvents.Snapshot()
            .Where(item => item.Kind == RuntimeHubEventKind.DiagnosticRaised)
            .Select(item => (RuntimeDiagnosticRaised)item.Payload)
            .Select(item => new DiagnosticDto(
                item.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture),
                item.Severity switch
                {
                    RuntimeDiagnosticSeverity.Error or RuntimeDiagnosticSeverity.Critical => "error",
                    RuntimeDiagnosticSeverity.Warning => "warning",
                    _ => "info",
                },
                item.ErrorCode,
                _s.Text(RuntimeDiagnosticPresenter.ResourceKeyFor(item.ErrorCode))));
        return [.. logged.Concat(live).OrderByDescending(item => item.Time, StringComparer.Ordinal).Take(500)];
    }

    private static string Severity(Controls.StatusSeverity severity) => severity switch
    {
        Controls.StatusSeverity.Critical => "error",
        Controls.StatusSeverity.Warning => "warning",
        _ => "info",
    };

    // -- update ---------------------------------------------------------------------------------

    private UpdateStateDto UpdateState() => ToDto(_s.Updates.Snapshot);

    private static UpdateStateDto ToDto(AppUpdateSnapshot snapshot) => new(
        snapshot.Status,
        snapshot.CurrentVersion,
        snapshot.AvailableVersion,
        snapshot.InstallerIsAuthenticodeSigned,
        snapshot.ErrorCode);

    private static Guid ParseId(string value) =>
        Guid.TryParse(value, out Guid id) && id != Guid.Empty ? id : throw new BridgeException("bridge.invalidId", value);
}

/// <summary>The services the bridge maps onto, resolved once from the container.</summary>
public sealed record AppBridgeServices(
    ISettingsService Settings,
    ICaptureProbe Capture,
    IStillFrameProbe StillFrames,
    IOcrProbe Ocr,
    ISecretReferenceService Secrets,
    ITranslationProbe Translation,
    IProfileService Profiles,
    IWorkbenchService Workbench,
    IRuntimeControlService Runtime,
    IHistoryService History,
    IGlossaryService Glossary,
    IDiagnosticsService Diagnostics,
    RuntimeEventHub RuntimeEvents,
    IAppUpdateService Updates,
    CustomRestAdapterStore CustomAdapters,
    LocalModelManagementService Models,
    IOcrLanguageAvailability OcrLanguages,
    IProfileTargetDirectory ProfileTargets,
    ResourceTextLookup Text);

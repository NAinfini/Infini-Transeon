using System.Globalization;
using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.App.State;
using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Profiles;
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
}

/// <summary>
/// The page's view of the application: every protocol method is a thin mapping onto an existing
/// service, and service events are forwarded as protocol events. API keys only ever travel from the
/// page into the credential store; nothing here sends a secret back.
/// </summary>
public sealed class AppBridge : IStartupUpdateDialog
{
    private const int SnapshotLongEdge = 1600;

    private readonly AppBridgeServices _s;
    private readonly IAppHost _host;
    private readonly string _appVersion;
    private TaskCompletionSource<bool>? _pendingUpdateAnswer;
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
        d.Register<TargetParams, SnapshotDto>("targets.snapshot", SnapshotAsync);
        d.Register("providers.list", ProvidersAsync);
        d.Register<SetKeyParams, ProviderDto>("providers.setKey", SetKeyAsync);
        d.Register<ClearKeyParams, ProviderDto>("providers.clearKey", ClearKeyAsync);
        d.Register<ProviderTestParams, ProviderTestDto>("providers.test", TestProviderAsync);
        d.Register("profiles.list", ProfilesAsync);
        d.Register<QuickProfileParams, ProfileIdDto>("profiles.saveQuick", SaveQuickAsync);
        d.Register<ProfileIdDto, object?>("profiles.delete", async (p, ct) =>
        {
            await _s.Profiles.DeleteAsync(ParseId(p.ProfileId), ct).ConfigureAwait(true);
            return null;
        });
        d.Register<ProfileIdDto, ProfileSettingsDto>("profiles.get", (p, ct) => ProfileSettingsAsync(ParseId(p.ProfileId), ct));
        d.Register<ProfileSettingsDto, ProfileSettingsDto>("profiles.update", UpdateProfileAsync);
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
            _s.Preferences.Load().CheckUpdatesOnStartup,
            settings.CloseToTray,
            settings.StrictOffline,
            settings.HistoryRetention,
            [.. settings.EffectiveHotkeys
                .Where(binding => binding.Action != AppHotkeyAction.RetranslateCurrent)
                .Select(binding => new HotkeyDto(binding.Action.ToString(), binding.Gesture, binding.Enabled))]);
    }

    private async Task<SettingsDto> UpdateSettingsAsync(SettingsPatch patch, CancellationToken cancellationToken)
    {
        ApplicationSettings current = await _s.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
        IReadOnlyList<AppHotkeyBinding> hotkeys = current.EffectiveHotkeys;
        if (patch.Hotkeys is not null)
        {
            hotkeys = [.. hotkeys.Select(binding =>
                patch.Hotkeys.FirstOrDefault(edit => edit.Action == binding.Action.ToString()) is { } edit
                    ? HotkeyBindingRules.Normalize(binding with { Gesture = edit.Gesture.Trim(), Enabled = edit.Enabled })
                    : binding)];
            foreach (AppHotkeyBinding binding in hotkeys)
            {
                if (binding.Enabled && !HotkeyGesture.TryParse(binding.Gesture, out _))
                    throw new BridgeException("hotkey.gesture.invalid", binding.Action.ToString());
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
            Hotkeys = hotkeys,
        };
        await _s.Settings.UpdateAsync(updated, cancellationToken).ConfigureAwait(true);
        if (patch.CheckUpdatesOnStartup is bool check)
            _s.Preferences.Save(_s.Preferences.Load() with { CheckUpdatesOnStartup = check });
        if (patch.UiLanguage is not null && patch.UiLanguage != current.UiLanguage)
            _host.ApplyUiLanguage(patch.UiLanguage);
        if (patch.Hotkeys is not null)
            _host.ApplyHotkeys(hotkeys);
        if (patch.StrictOffline is not null || patch.HistoryRetention is not null)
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

    private async Task<IReadOnlyList<CaptureProbeTarget>> ProbeAsync(CancellationToken cancellationToken) =>
        (await _s.Capture.ProbeAsync(new CaptureProbeRequest(NameFilter: null), cancellationToken).ConfigureAwait(true)).Targets;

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

    private async Task<SnapshotDto> SnapshotAsync(TargetParams parameters, CancellationToken cancellationToken)
    {
        CaptureProbeTarget target = await FindTargetAsync(parameters.TargetId, cancellationToken).ConfigureAwait(true);
        StillFrameProbeResult frame = await _s.StillFrames.CaptureAsync(
            new StillFrameProbeRequest(target.NativeHandle, target.Kind, SnapshotLongEdge),
            cancellationToken).ConfigureAwait(true);
        byte[] png = await EncodePngAsync(frame).ConfigureAwait(true);
        return new SnapshotDto("data:image/png;base64," + Convert.ToBase64String(png), frame.PixelWidth, frame.PixelHeight);
    }

    private static async Task<byte[]> EncodePngAsync(StillFrameProbeResult frame)
    {
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)frame.PixelWidth,
            (uint)frame.PixelHeight,
            96,
            96,
            frame.BgraPixels);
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
            .Where(row => row.IsTranslationProvider || row.AcceptsImageInput)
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
        row.Endpoint);

    // -- profiles -------------------------------------------------------------------------------

    private async Task<IReadOnlyList<ProfileSummaryDto>> ProfilesAsync(CancellationToken cancellationToken)
    {
        var summaries = new List<ProfileSummaryDto>();
        foreach (ProfileCard card in await _s.Profiles.GetProfilesAsync(cancellationToken).ConfigureAwait(true))
        {
            ProfileEditModel? edit = await _s.Profiles.LoadForEditAsync(card.ProfileId, cancellationToken).ConfigureAwait(true);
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
            [captureTarget]), cancellationToken).ConfigureAwait(true);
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
            [.. draft.Targets.Select(target => new TargetSettingsDto(
                target.TargetId.ToString(),
                target.Name,
                [.. target.Regions.Select(region => ToDto(region, draft.ActiveTranslationGroupId))]))]);
    }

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
        region.VisionFallbackMinimumConfidence);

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
        WorkbenchProfileDraft updated = draft with
        {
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
                    ? Apply(region, r, draft.ActiveTranslationGroupId)
                    : region)],
            })],
        };
        await _s.Workbench.SaveAndApplyAsync(updated, cancellationToken).ConfigureAwait(true);
        return await ProfileSettingsAsync(profileId, cancellationToken).ConfigureAwait(true);
    }

    private static WorkbenchRegionDraft Apply(WorkbenchRegionDraft region, RegionSettingsDto edit, Guid activeGroup)
    {
        WorkbenchChannelDraft[] channels = [.. region.Channels];
        WorkbenchChannelDraft? primary = ActiveChannels(region, activeGroup).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(edit.ProviderId))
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
            errorCode);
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
        [.. state.PendingSuggestions.Select(item => new GlossarySuggestionDto(item.Source, item.Kind.ToString(), item.Occurrences))]);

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
    UiPreferencesStore Preferences,
    ICaptureProbe Capture,
    IStillFrameProbe StillFrames,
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
    ResourceTextLookup Text);

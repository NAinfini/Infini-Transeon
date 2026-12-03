using InfiniTranseon.App.State;
using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Privacy;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Runtime;
using InfiniTranseon.Core.Settings;
using InfiniTranseon.Core.Storage;
using InfiniTranseon.Core.Diagnostics;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// Raised when a profile cannot be turned into a runnable engine binding. Carries a stable
/// reason code (localized by the UI as <c>engine.start.{ReasonCode}</c>) plus the human detail
/// (target names, probe errors) shown verbatim.
/// </summary>
public sealed class EngineStartException : Exception
{
    public EngineStartException(string reasonCode, string detail)
        : base($"engine.start.{reasonCode}: {detail}")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        ReasonCode = reasonCode;
        Detail = detail;
    }

    public string ReasonCode { get; }

    public string Detail { get; }

    public string LocalizationKey => $"engine.start.{ReasonCode}";
}

/// <summary>
/// Real engine runtime facade for the UI. Each start loads the profile document, resolves its
/// enabled capture targets against the live capture probe (window handles, monitor handles,
/// pixel sizes), builds the runtime profile binding, and launches a fresh one-shot
/// <see cref="EngineRuntimeService"/>. Every failure path is explicit: unknown profiles,
/// unmatched targets, a missing EngineHost executable (status carries the searched paths), and
/// protocol-unsupported operations all propagate typed errors to the caller.
/// </summary>
public sealed class RealRuntimeControlService : IRuntimeControlService, IAsyncDisposable
{
    /// <summary>Creates the one-shot engine for a resolved binding (test seam).</summary>
    public delegate IEngineRuntime EngineFactory(
        ProfileDocument profile,
        RuntimeProfileBinding binding,
        IRuntimeTranslationRecordSink? historySink,
        ApplicationSettings settings);

    private readonly ProfileRepository _profiles;
    private readonly ICaptureProbe _captureProbe;
    private readonly ISettingsService _settings;
    private readonly ISecretReferenceService _secrets;
    private readonly IBoundCredentialStore _credentials;
    private readonly RuntimeCapabilitiesService _capabilities;
    private readonly RuntimeStateStore _runtimeState;
    private readonly RuntimeEventHub _eventHub;
    private readonly AppDataOptions _options;
    private readonly EngineFactory _engineFactory;
    private readonly AppStatusLog? _statusLog;
    private readonly CustomRestAdapterStore? _customRestAdapters;
    private readonly LocalModelManagementService? _localModels;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Throttle for the Trace-level admission-rejected status event: logging every single rejection
    // would flood the JSONL log during a burst of stale results (e.g. right after a translator-group
    // switch floods the old channel run's in-flight results). Only the 1st, (N+1)th, (2N+1)th, ...
    // rejection is logged; the hub's per-reason counters (see RuntimeEventHub) remain exact.
    private const int RejectionLogInterval = 50;
    private int _rejectionLogCounter;
    private int _ocrLogCounter;

    // Set whenever a new engine instance is subscribed (fresh start or hot/cold restart) and cleared
    // once the first live OCR/translation event of that instance has told RuntimeStateStore to adopt
    // its runtime epoch. IEngineRuntime carries no epoch of its own; the epoch only exists inside the
    // tokens on OCR/translation/budget payloads, so it must be learned from the first such event.
    private bool _epochPending;

    private IEngineRuntime? _engine;
    private ProfileDocument? _activeProfile;
    private RuntimeProfileBinding? _activeBinding;
    private ApplicationSettings? _activeApplicationSettings;
    private HashSet<string> _activeCustomProviderIds = new(StringComparer.OrdinalIgnoreCase);
    private EngineRuntimeStatusChange? _lastChange;
    private readonly HashSet<Guid> _pausedProfileTargets = [];
    private readonly HashSet<Guid> _hiddenProfileTargets = [];
    // Engine lifecycle events arrive off the UI thread; guarded by its own lock.
    private readonly HashSet<TargetInstanceId> _closedTargets = [];
    private bool _isPaused;
    private bool _isOverlayVisible = true;
    private volatile bool _localModelsOnCpu;
    private volatile string? _localModelsError;
    // Set when local OCR read with the CPU recognizer while the vision model was still loading.
    private int _readWhileVisionLoading;

    public RealRuntimeControlService(
        ProfileRepository profiles,
        ICaptureProbe captureProbe,
        ISettingsService settings,
        ISecretReferenceService secrets,
        IBoundCredentialStore credentials,
        RuntimeCapabilitiesService capabilities,
        RuntimeStateStore runtimeState,
        RuntimeEventHub eventHub,
        AppDataOptions options,
        AppStatusLog? statusLog = null,
        CustomRestAdapterStore? customRestAdapters = null,
        LocalModelManagementService? localModels = null)
        : this(
            profiles,
            captureProbe,
            settings,
            secrets,
            credentials,
            capabilities,
            runtimeState,
            eventHub,
            options,
            engineFactory: null,
            statusLog: statusLog,
            customRestAdapters: customRestAdapters,
            localModels: localModels)
    {
    }

    // Test seam: inject a scripted engine factory instead of launching the native EngineHost.
    public RealRuntimeControlService(
        ProfileRepository profiles,
        ICaptureProbe captureProbe,
        ISettingsService settings,
        ISecretReferenceService secrets,
        IBoundCredentialStore credentials,
        RuntimeCapabilitiesService capabilities,
        RuntimeStateStore runtimeState,
        RuntimeEventHub eventHub,
        AppDataOptions options,
        EngineFactory? engineFactory,
        AppStatusLog? statusLog = null,
        CustomRestAdapterStore? customRestAdapters = null,
        LocalModelManagementService? localModels = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(captureProbe);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(runtimeState);
        ArgumentNullException.ThrowIfNull(eventHub);
        ArgumentNullException.ThrowIfNull(options);
        _profiles = profiles;
        _captureProbe = captureProbe;
        _settings = settings;
        _secrets = secrets;
        _credentials = credentials;
        _capabilities = capabilities;
        _runtimeState = runtimeState;
        _eventHub = eventHub;
        _options = options;
        _statusLog = statusLog;
        _customRestAdapters = customRestAdapters;
        _localModels = localModels;
        _engineFactory = engineFactory ?? (EngineFactory)((_, binding, history, settings) =>
            EngineRuntimeComposition.CreateEngine(
                binding,
                _credentials,
                history,
                _options.DatabasePath,
                _customRestAdapters?.Load(),
                settings.PerformancePreset,
                settings.ReducedMotion,
                settings.EffectiveProviderEndpoints,
                _localModels,
                _options,
                OcrRuntimeBackendResolver.ToPreference(settings.OcrBackend),
                settings.EffectiveProviderModels,
                settings.EffectiveProviderReasoningEfforts,
                _customRestAdapters?.LoadOpenAiCompatible(),
                OnLocalModels));
    }

    // A worker that did not start is not a worker on the CPU: the page shows the failure instead.
    public bool LocalModelsOnCpu => _engine is not null && _localModelsOnCpu && _localModelsError is null;

    public string? LocalModelsError => _engine is null ? null : _localModelsError;

    /// <summary>
    /// Records where the local models run, once per worker launch and once per OCR fallback, or why
    /// the worker did not start, and tells the page when they run on the CPU or failed. The device
    /// description is reduced to a log-safe token: it names hardware, never user content.
    /// </summary>
    private void OnLocalModels(LocalModelReport report)
    {
        // The page's CPU notice says no usable graphics card was found, which is not true while the
        // models still load onto one, while a failed worker restarts or when one block was read on
        // the CPU, nor when automatic OCR skipped the accurate tier because its packages are not
        // installed; only a report that settles where they run changes it.
        if (report.VisionFallbackCode is not (PaddleOcrUnavailableException.VisionLoadingCode or
            PaddleOcrUnavailableException.VisionWorkerFailedCode or PaddleOcrUnavailableException.VisionBlockFailedCode or
            PaddleOcrUnavailableException.LanguageNotInstalledCode))
            _localModelsOnCpu = report.Ready is not { UsesGpu: true };
        if (report.WorkerFailure is not null) _localModelsError = report.WorkerFailure.Code;
        else if (report.Ready is not null) _localModelsError = null;
        var arguments = new Dictionary<string, StatusArgument>(StringComparer.Ordinal);
        if (report.WorkerFailure is { } failure)
        {
            arguments["reason"] = StatusArgument.Id(failure.Code);
            arguments["nativeError"] = failure.NativeError;
        }
        else if (report.Ready is { } ready)
        {
            arguments["gpu"] = ready.UsesGpu;
            arguments["device"] = StatusArgument.Id(LogToken(ready.Device));
            arguments["gpuMemoryUsedMiB"] = ready.GpuMemoryUsedBytes / (1024 * 1024);
            arguments["visionOcrLoaded"] = ready.RecognizerLoaded;
            arguments["warmUpMilliseconds"] = ready.WarmUpMilliseconds;
            // Zero says keep-warm is off: no model runs on a GPU, so there are no clocks to hold.
            arguments["keepWarmMilliseconds"] = ready.KeepWarmMilliseconds;
        }
        else
        {
            arguments["reason"] = StatusArgument.Id(report.VisionFallbackCode);
        }
        if (report.Gpu is { } gpu)
        {
            // The adapter picked before Vulkan ran, the one driver the worker may load, and the
            // drivers of the other GPUs it was kept from loading.
            arguments["gpuAdapter"] = StatusArgument.Id(LogToken(gpu.Adapter));
            arguments["vulkanDriver"] = StatusArgument.Id(LogToken(gpu.VulkanDriver));
            arguments["excludedVulkanDrivers"] = StatusArgument.Id(
                gpu.OtherVulkanDrivers.Length == 0 ? "none" : LogToken(gpu.OtherVulkanDrivers));
        }
        _statusLog?.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "app.model",
            report.WorkerFailure is not null ? "localModels.workerFailed"
                : report.Ready is null ? "localModels.visionFallback" : "localModels.ready",
            "status.app.model",
            report.WorkerFailure is not null ? StatusEventSeverity.Error
                : _localModelsOnCpu ? StatusEventSeverity.Warning : StatusEventSeverity.Information,
            arguments));
        TargetsChanged?.Invoke(this, EventArgs.Empty);
        if (report.VisionFallbackCode == PaddleOcrUnavailableException.VisionLoadingCode)
            Volatile.Write(ref _readWhileVisionLoading, 1);
        else if (report.Ready is { RecognizerLoaded: true } && Interlocked.Exchange(ref _readWhileVisionLoading, 0) == 1)
            _ = RereadWithVisionAsync();
    }

    /// <summary>
    /// The screen read while the vision model loaded was read by the CPU recognizer, and a screen
    /// that does not change is not read again: once the vision model is ready, every region is
    /// read once more with it, as "Translate now" does.
    /// </summary>
    private async Task RereadWithVisionAsync()
    {
        try
        {
            await RequestManualOcrAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A rejected or failed manual pass is already recorded; one without an engine is not.
            if (exception is InvalidOperationException { Message: "engine.runtime.notRunning" })
                _statusLog?.Record(new StatusEvent(
                    DateTimeOffset.UtcNow,
                    "runtime.control",
                    "runtime.ocr.visionReread.notRunning",
                    "status.runtime.control.manualOcrFailed",
                    StatusEventSeverity.Information,
                    new Dictionary<string, StatusArgument>()));
        }
    }

    private static string LogToken(string text)
    {
        string token = new([.. text.Select(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or ':' or '/' ? character : '_')]);
        return token.Length == 0 ? "unknown" : token[..Math.Min(token.Length, 128)];
    }

    public EngineRuntimeStatus Status =>
        _engine?.Status ?? _lastChange?.Status ?? EngineRuntimeStatus.Stopped;

    public EngineRuntimeStatusChange? LastChange => _lastChange;

    public bool IsPaused => _isPaused;

    public bool IsOverlayVisible => _isOverlayVisible;

    public bool IsTargetClosed
    {
        get
        {
            RuntimeProfileBinding? binding = _activeBinding;
            if (_engine is null || binding is null || binding.Targets.Count == 0) return false;
            lock (_closedTargets)
                return binding.Targets.All(target => _closedTargets.Contains(target.TargetInstanceId));
        }
    }

    public event EventHandler<EngineRuntimeStatusChange>? StatusChanged;

    public event EventHandler? TargetsChanged;

    public IReadOnlyList<RunningTarget> GetRunningTargets()
    {
        IEngineRuntime? engine = _engine;
        ProfileDocument? profile = _activeProfile;
        RuntimeProfileBinding? binding = _activeBinding;
        if (engine is null || profile is null || binding is null)
        {
            return [];
        }

        return engine.TargetSnapshots
            .Select(snapshot =>
            {
                RuntimeTargetBinding? bound = binding.Targets.FirstOrDefault(
                    target => target.TargetInstanceId == snapshot.TargetInstanceId);
                int regionCount = bound?.ProfileTarget.Regions.Count(region => region.Enabled) ?? 0;
                (string health, Controls.StatusSeverity severity) = Describe(snapshot.State);
                return new RunningTarget(
                    profile.Name,
                    bound?.ProfileTarget.Name ?? snapshot.TargetInstanceId.Value.ToString("n"),
                    health,
                    severity,
                    // Protocol v1 publishes no per-target latency metric; never fabricate one.
                    "—",
                    regionCount.ToString());
            })
            .ToArray();
    }

    public IReadOnlyList<RuntimeTargetDescriptor> GetRuntimeTargetDescriptors()
    {
        ProfileDocument? profile = _activeProfile;
        RuntimeProfileBinding? binding = _activeBinding;
        if (profile is null || binding is null)
        {
            return [];
        }

        return binding.Targets.Select(target => new RuntimeTargetDescriptor(
            new AppHotkeyTargetReference(profile.ProfileId, target.ProfileTarget.TargetId),
            target.TargetInstanceId,
            target.ProfileTarget.Kind switch
            {
                CaptureTargetKind.Window => RuntimeCaptureTargetKind.Window,
                CaptureTargetKind.Display => RuntimeCaptureTargetKind.Monitor,
                CaptureTargetKind.DesktopFixedRegion => RuntimeCaptureTargetKind.DesktopRegion,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(target.ProfileTarget.Kind),
                    target.ProfileTarget.Kind,
                    null),
            },
            target.NativeHandle)).ToArray();
    }

    public async Task StartAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
        {
            throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_engine is not null && _engine.Status is EngineRuntimeStatus.Running
                or EngineRuntimeStatus.Starting or EngineRuntimeStatus.Locating
                or EngineRuntimeStatus.Restarting or EngineRuntimeStatus.Stopping)
            {
                throw new EngineStartException("alreadyRunning", _activeProfile?.Name ?? string.Empty);
            }

            // EngineRuntimeService instances are one-shot; a previous stopped/faulted instance is
            // replaced by a fresh launch.
            await DisposeEngineAsync().ConfigureAwait(false);

            ProfileDocument storedProfile =
                await _profiles.LoadAsync(profileId, cancellationToken).ConfigureAwait(false)
                ?? throw new EngineStartException("profileNotFound", profileId.ToString("D"));
            ApplicationSettings applicationSettings =
                await _settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            ProfileDocument profile = ApplyApplicationPolicies(storedProfile, applicationSettings);
            await EnsureProviderReadinessAsync(profile, cancellationToken).ConfigureAwait(false);
            RuntimeProfileBinding binding =
                await ResolveBindingAsync(profile, cancellationToken).ConfigureAwait(false);
            await CheckLocalModelsAsync(cancellationToken).ConfigureAwait(false);
            IRuntimeTranslationRecordSink? historySink =
                CreateHistorySink(profile, applicationSettings);

            _localModelsOnCpu = false;
            _localModelsError = null;
            Volatile.Write(ref _readWhileVisionLoading, 0);
            IEngineRuntime engine = _engineFactory(
                profile,
                binding,
                historySink,
                applicationSettings);
            Subscribe(engine);
            _engine = engine;
            _activeProfile = profile;
            _activeBinding = binding;
            _activeApplicationSettings = applicationSettings;
            _activeCustomProviderIds = CurrentCustomProviderIds();
            try
            {
                await engine.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The last status change (Faulted / ExecutableNotFound with searched paths) was
                // already captured through OnEngineStatusChanged before the throw, and the engine
                // logged the cause. The caller gets the engine's code instead of exception prose.
                await DisposeEngineAsync().ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested &&
                    _lastChange is { Status: EngineRuntimeStatus.Faulted, ErrorCode: { } code })
                    throw new InvalidOperationException(code, exception);
                throw;
            }

            _isPaused = false;
            _isOverlayVisible = true;
            _pausedProfileTargets.Clear();
            _hiddenProfileTargets.Clear();
            TargetsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IEngineRuntime? engine = _engine;
            if (engine is null)
            {
                return;
            }
            try
            {
                await engine.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Whoever claims the engine slot owns releasing it. A stop that reports a failure
                // still has to hand the slot back, or StartAsync keeps rejecting the profile as
                // already running for the rest of the session.
                await DisposeEngineAsync().ConfigureAwait(false);
                TargetsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IEngineRuntime engine = RequireEngine();
            RuntimeProfileBinding binding = RequireBinding();
            if (paused)
            {
                await engine.PauseAllAsync(cancellationToken).ConfigureAwait(false);
                _pausedProfileTargets.UnionWith(
                    binding.Targets.Select(target => target.ProfileTarget.TargetId));
            }
            else
            {
                await engine.ResumeAllAsync(cancellationToken).ConfigureAwait(false);
                _pausedProfileTargets.Clear();
            }
            UpdateAggregateControlState(binding);
            _statusLog?.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "runtime.control",
                paused ? "runtime.control.paused" : "runtime.control.resumed",
                "status.runtime.control.pause",
                StatusEventSeverity.Information,
                new Dictionary<string, StatusArgument>
                {
                    ["paused"] = paused,
                    ["targetCount"] = binding.Targets.Count,
                }));
            TargetsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IEngineRuntime engine = RequireEngine();
            RuntimeProfileBinding binding = RequireBinding();
            await engine.SetOverlayVisibleAsync(visible, cancellationToken).ConfigureAwait(false);
            if (visible)
            {
                _hiddenProfileTargets.Clear();
            }
            else
            {
                _hiddenProfileTargets.UnionWith(
                    binding.Targets.Select(target => target.ProfileTarget.TargetId));
            }
            UpdateAggregateControlState(binding);
            _statusLog?.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "runtime.control",
                visible ? "runtime.overlay.shown" : "runtime.overlay.hidden",
                "status.runtime.control.overlay",
                StatusEventSeverity.Information,
                new Dictionary<string, StatusArgument>
                {
                    ["visible"] = visible,
                    ["targetCount"] = binding.Targets.Count,
                }));
            TargetsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RequestManualOcrAsync(CancellationToken cancellationToken = default)
    {
        IEngineRuntime engine = RequireEngine();
        try
        {
            await engine.RequestManualOcrAsync(cancellationToken).ConfigureAwait(false);
            _statusLog?.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "runtime.control",
                "runtime.ocr.manual.scheduled",
                "status.runtime.control.manualOcr",
                StatusEventSeverity.Information,
                new Dictionary<string, StatusArgument>()));
        }
        catch (EngineRuntimeCommandRejectedException exception)
        {
            _statusLog?.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "runtime.control",
                exception.ErrorCode,
                "status.runtime.control.manualOcrRejected",
                StatusEventSeverity.Warning,
                new Dictionary<string, StatusArgument>
                {
                    ["operation"] = StatusArgument.Id(exception.OperationKey),
                }));
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _statusLog?.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "runtime.control",
                "runtime.ocr.manual.failed",
                "status.runtime.control.manualOcrFailed",
                StatusEventSeverity.Error,
                new Dictionary<string, StatusArgument>
                {
                    ["exceptionType"] = StatusArgument.Id(exception.GetType().Name),
                }));
            throw;
        }
    }

    public async Task DismissOnDemandAsync(CancellationToken cancellationToken = default) =>
        await RequireEngine().DismissOnDemandAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> ToggleHistoryPanelAsync(CancellationToken cancellationToken = default) =>
        await RequireEngine().ToggleHistoryPanelAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> ReplaySpeechAsync(CancellationToken cancellationToken = default) =>
        await RequireEngine().ReplaySpeechAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<string>> GetRecentSourceTextAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        IEngineRuntime? engine = _engine;
        if (engine is null || _activeBinding?.Profile.ProfileId != profileId)
            return [];
        return await engine.GetRecentSourceTextAsync(profileId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TranslationGroupOption>> GetActiveTranslationGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _activeProfile?.TranslationGroups
                .OrderByDescending(group => group.TranslationGroupId ==
                    _activeProfile.ActiveTranslationGroupId)
                .Select(group => new TranslationGroupOption(group.TranslationGroupId, group.Name))
                .ToArray() ?? [];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TranslationGroupSwitchResult> SwitchTranslationGroupAsync(
        Guid translationGroupId,
        CancellationToken cancellationToken = default)
    {
        if (translationGroupId == Guid.Empty)
            throw new ArgumentException("Translation group ID cannot be empty.", nameof(translationGroupId));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProfileDocument? previous = _activeProfile;
            if (previous is null || _engine?.Status != EngineRuntimeStatus.Running)
                return new(false, "translationGroup.noRunningProfile", 0, 0);
            if (!previous.TranslationGroups.Any(group =>
                    group.TranslationGroupId == translationGroupId))
                return new(false, "translationGroup.unknown", 0, 0);
            if (previous.ActiveTranslationGroupId == translationGroupId)
                return new(true, "translationGroup.alreadyActive", 0, 0);

            ProfileDocument updated = previous with
            {
                ActiveTranslationGroupId = translationGroupId,
            };
            await _profiles.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            try
            {
                ProfileRuntimeApplyResult applyResult = await ApplyProfileLockedAsync(
                    updated.ProfileId,
                    cancellationToken).ConfigureAwait(false);
                if (applyResult == ProfileRuntimeApplyResult.SavedOnly)
                {
                    throw new InvalidOperationException("translationGroup.runtimeStopped");
                }
                RuntimeVisibleReplayResult replay =
                    (_engine as ITranslationGroupReplayResultSource)?.LastTranslationGroupReplay
                    ?? new RuntimeVisibleReplayResult(
                        ReplayedTargetCount: 0,
                        WaitingTargetCount: GetRuntimeTargetDescriptors().Count);
                int replayed = replay.ReplayedTargetCount;
                int waiting = replay.WaitingTargetCount;
                string status = waiting > 0
                    ? "translationGroup.appliedWaitingForOcr"
                    : "translationGroup.appliedAndRetranslated";
                _statusLog?.Record(new StatusEvent(
                    DateTimeOffset.UtcNow,
                    "runtime.translationGroup",
                    status,
                    "status.runtime.translationGroup",
                    StatusEventSeverity.Information,
                    new Dictionary<string, StatusArgument>
                    {
                        ["profileId"] = updated.ProfileId,
                        ["translationGroupId"] = translationGroupId,
                        ["replayedTargetCount"] = replayed,
                        ["waitingTargetCount"] = waiting,
                    }));
                return new(true, status, replayed, waiting);
            }
            catch (Exception switchingFailure)
            {
                var rollbackFailures = new List<Exception>();
                try
                {
                    await _profiles.SaveAsync(previous, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }
                try
                {
                    await ApplyProfileLockedAsync(previous.ProfileId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }
                if (rollbackFailures.Count > 0)
                {
                    throw new AggregateException(
                        "Translator-group switching failed and rollback was incomplete.",
                        [switchingFailure, .. rollbackFailures]);
                }
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeScopedControlResult> TogglePausedAsync(
        RuntimeTargetSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IEngineRuntime engine = RequireEngine();
            RuntimeProfileBinding binding = RequireBinding();
            RuntimeTargetBinding[] targets = ResolveSelection(selection, binding);
            if (targets.Length == 0)
            {
                return RecordNoMatchingTarget("pause", selection);
            }

            bool pause = !targets.All(target =>
                _pausedProfileTargets.Contains(target.ProfileTarget.TargetId));
            if (selection.Mode == RuntimeTargetSelectionMode.AllTargets)
            {
                if (pause)
                {
                    await engine.PauseAllAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await engine.ResumeAllAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                ITargetScopedEngineRuntime targetScoped = RequireTargetScoped(engine);
                await targetScoped.SetTargetsPausedAsync(
                    targets.Select(target => target.TargetInstanceId).ToArray(),
                    pause,
                    cancellationToken).ConfigureAwait(false);
            }

            foreach (RuntimeTargetBinding target in targets)
            {
                if (pause) _pausedProfileTargets.Add(target.ProfileTarget.TargetId);
                else _pausedProfileTargets.Remove(target.ProfileTarget.TargetId);
            }
            UpdateAggregateControlState(binding);
            RecordScopedApplied("pause", selection, targets.Length, pause);
            TargetsChanged?.Invoke(this, EventArgs.Empty);
            return new RuntimeScopedControlResult(
                true,
                pause ? "runtime.control.paused" : "runtime.control.resumed",
                targets.Length);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeScopedControlResult> ToggleOverlayAsync(
        RuntimeTargetSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IEngineRuntime engine = RequireEngine();
            RuntimeProfileBinding binding = RequireBinding();
            RuntimeTargetBinding[] targets = ResolveSelection(selection, binding);
            if (targets.Length == 0)
            {
                return RecordNoMatchingTarget("overlay", selection);
            }

            bool visible = !targets.All(target =>
                !_hiddenProfileTargets.Contains(target.ProfileTarget.TargetId));
            if (selection.Mode == RuntimeTargetSelectionMode.AllTargets)
            {
                await engine.SetOverlayVisibleAsync(visible, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                ITargetScopedEngineRuntime targetScoped = RequireTargetScoped(engine);
                await targetScoped.SetTargetsOverlayVisibleAsync(
                    targets.Select(target => target.TargetInstanceId).ToArray(),
                    visible,
                    cancellationToken).ConfigureAwait(false);
            }

            foreach (RuntimeTargetBinding target in targets)
            {
                if (visible) _hiddenProfileTargets.Remove(target.ProfileTarget.TargetId);
                else _hiddenProfileTargets.Add(target.ProfileTarget.TargetId);
            }
            UpdateAggregateControlState(binding);
            RecordScopedApplied("overlay", selection, targets.Length, visible);
            TargetsChanged?.Invoke(this, EventArgs.Empty);
            return new RuntimeScopedControlResult(
                true,
                visible ? "runtime.overlay.shown" : "runtime.overlay.hidden",
                targets.Length);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeScopedControlResult> RequestManualOcrAsync(
        RuntimeTargetSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IEngineRuntime engine = RequireEngine();
            RuntimeProfileBinding binding = RequireBinding();
            RuntimeTargetBinding[] targets = ResolveSelection(selection, binding);
            if (targets.Length == 0)
            {
                return RecordNoMatchingTarget("manualOcr", selection);
            }

            RuntimeManualOcrRequest request =
                selection.Mode == RuntimeTargetSelectionMode.AllTargets
                    ? RuntimeManualOcrRequest.AllTargets
                    : RuntimeManualOcrRequest.Explicit(
                        targets.Select(target => target.TargetInstanceId));
            await RequireTargetScoped(engine)
                .RequestManualOcrAsync(request, cancellationToken)
                .ConfigureAwait(false);
            RecordScopedApplied(
                "manualOcr",
                selection,
                targets.Length,
                state: true);
            return new RuntimeScopedControlResult(
                true,
                "runtime.ocr.manual.scheduled",
                targets.Length);
        }
        catch (EngineRuntimeCommandRejectedException exception)
        {
            _statusLog?.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "runtime.control",
                exception.ErrorCode,
                "status.runtime.control.manualOcrRejected",
                StatusEventSeverity.Warning,
                new Dictionary<string, StatusArgument>
                {
                    ["operation"] = StatusArgument.Id(exception.OperationKey),
                    ["scope"] = selection.Mode,
                }));
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProfileRuntimeApplyResult> ApplyProfileAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ApplyProfileLockedAsync(profileId, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProfileRuntimeApplyResult> ApplySettingsAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _activeProfile is { } profile
                ? await ApplyProfileLockedAsync(profile.ProfileId, cancellationToken)
                    .ConfigureAwait(false)
                : ProfileRuntimeApplyResult.SavedOnly;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ProfileRuntimeApplyResult> ApplyProfileLockedAsync(
        Guid profileId,
        CancellationToken cancellationToken)
    {
        ProfileDocument storedProfile =
            await _profiles.LoadAsync(profileId, cancellationToken).ConfigureAwait(false)
            ?? throw new EngineStartException("profileNotFound", profileId.ToString("D"));
        ApplicationSettings applicationSettings =
            await _settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        ProfileDocument updated = ApplyApplicationPolicies(storedProfile, applicationSettings);
        if (_engine is null ||
            _engine.Status != EngineRuntimeStatus.Running ||
            _activeProfile?.ProfileId != profileId ||
            _activeBinding is null)
        {
            return ProfileRuntimeApplyResult.SavedOnly;
        }

        await EnsureProviderReadinessAsync(updated, cancellationToken).ConfigureAwait(false);

        bool requiresRebuild = RequiresEngineRebuild(
            _activeProfile,
            updated,
            _activeApplicationSettings,
            applicationSettings,
            !_activeCustomProviderIds.SetEquals(CurrentCustomProviderIds()));
        if (!requiresRebuild &&
            _engine is IHotConfigurableEngineRuntime hot &&
            TryCreateHotBinding(updated, _activeBinding, out RuntimeProfileBinding? binding))
        {
            try
            {
                await hot.ApplyProfileAsync(binding!, cancellationToken)
                    .ConfigureAwait(false);
                _activeProfile = updated;
                _activeBinding = binding;
                _activeApplicationSettings = applicationSettings;
                _activeCustomProviderIds = CurrentCustomProviderIds();
                _statusLog?.Record(new StatusEvent(
                    DateTimeOffset.UtcNow,
                    "runtime.configuration",
                    "runtime.configuration.hotApplied",
                    "status.runtime.configuration.hotApplied",
                    StatusEventSeverity.Information,
                    new Dictionary<string, StatusArgument>
                    {
                        ["profileId"] = profileId,
                        ["profileRevision"] = binding!.ProfileRevision,
                    }));
                TargetsChanged?.Invoke(this, EventArgs.Empty);
                return ProfileRuntimeApplyResult.HotApplied;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _statusLog?.Record(new StatusEvent(
                    DateTimeOffset.UtcNow,
                    "runtime.configuration",
                    "runtime.configuration.hotApplyFailed",
                    "status.runtime.configuration.restartFallback",
                    StatusEventSeverity.Warning,
                    new Dictionary<string, StatusArgument>
                    {
                        ["profileId"] = profileId,
                        ["exceptionType"] = StatusArgument.Id(exception.GetType().Name),
                    }));
            }
        }

        await DisposeEngineAsync(preserveControlState: true).ConfigureAwait(false);
        RuntimeProfileBinding restartedBinding =
            await ResolveBindingAsync(updated, cancellationToken).ConfigureAwait(false);
        await CheckLocalModelsAsync(cancellationToken).ConfigureAwait(false);
        IRuntimeTranslationRecordSink? historySink =
            CreateHistorySink(updated, applicationSettings);
        IEngineRuntime restarted = _engineFactory(
            updated,
            restartedBinding,
            historySink,
            applicationSettings);
        Subscribe(restarted);
        _engine = restarted;
        _activeProfile = updated;
        _activeBinding = restartedBinding;
        _activeApplicationSettings = applicationSettings;
        _activeCustomProviderIds = CurrentCustomProviderIds();
        try
        {
            await restarted.StartAsync(cancellationToken).ConfigureAwait(false);
            await RestoreScopedControlStateAsync(
                restarted,
                restartedBinding,
                cancellationToken).ConfigureAwait(false);
            TargetsChanged?.Invoke(this, EventArgs.Empty);
            return ProfileRuntimeApplyResult.Restarted;
        }
        catch
        {
            await DisposeEngineAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<RuntimeThumbnail?> RequestThumbnailAsync(
        Guid targetId,
        int maximumLongEdge,
        CancellationToken cancellationToken = default)
    {
        if (targetId == Guid.Empty)
            throw new ArgumentException("Target ID cannot be empty.", nameof(targetId));
        IEngineRuntime? engine = _engine;
        RuntimeProfileBinding? binding = _activeBinding;
        if (engine is null ||
            engine.Status != EngineRuntimeStatus.Running ||
            binding is null)
            return null;
        RuntimeTargetBinding? target = binding.Targets.FirstOrDefault(item =>
            item.ProfileTarget.TargetId == targetId);
        if (target is null) return null;
        return await engine.RequestThumbnailAsync(
            target.TargetInstanceId,
            maximumLongEdge,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeEngineAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private IEngineRuntime RequireEngine() =>
        _engine ?? throw new InvalidOperationException("engine.runtime.notRunning");

    private RuntimeProfileBinding RequireBinding() =>
        _activeBinding ?? throw new InvalidOperationException("engine.runtime.notRunning");

    private static ITargetScopedEngineRuntime RequireTargetScoped(IEngineRuntime engine) =>
        engine as ITargetScopedEngineRuntime ??
        throw new EngineRuntimeUnsupportedOperationException("targetScope");

    private RuntimeTargetBinding[] ResolveSelection(
        RuntimeTargetSelection selection,
        RuntimeProfileBinding binding)
    {
        if (selection.Mode == RuntimeTargetSelectionMode.AllTargets)
        {
            return binding.Targets.ToArray();
        }

        HashSet<AppHotkeyTargetReference> requested = selection.Targets.ToHashSet();
        return binding.Targets.Where(target => requested.Contains(
            new AppHotkeyTargetReference(
                binding.Profile.ProfileId,
                target.ProfileTarget.TargetId))).ToArray();
    }

    private RuntimeScopedControlResult RecordNoMatchingTarget(
        string operation,
        RuntimeTargetSelection selection)
    {
        _statusLog?.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "runtime.control",
            "runtime.control.noMatchingTarget",
            "status.runtime.control.noMatchingTarget",
            StatusEventSeverity.Warning,
            new Dictionary<string, StatusArgument>
            {
                ["operation"] = new StatusIdentifier(operation),
                ["scope"] = selection.Mode,
                ["resolvedTargetCount"] = 0,
            }));
        return new RuntimeScopedControlResult(
            false,
            "runtime.control.noMatchingTarget",
            0);
    }

    private void RecordScopedApplied(
        string operation,
        RuntimeTargetSelection selection,
        int targetCount,
        bool state) =>
        _statusLog?.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "runtime.control",
            $"runtime.control.{operation}.scopedApplied",
            "status.runtime.control.scopedApplied",
            StatusEventSeverity.Information,
            new Dictionary<string, StatusArgument>
            {
                ["operation"] = new StatusIdentifier(operation),
                ["scope"] = selection.Mode,
                ["resolvedTargetCount"] = targetCount,
                ["state"] = state,
            }));

    private void UpdateAggregateControlState(RuntimeProfileBinding binding)
    {
        Guid[] activeTargetIds = binding.Targets
            .Select(target => target.ProfileTarget.TargetId)
            .ToArray();
        _pausedProfileTargets.IntersectWith(activeTargetIds);
        _hiddenProfileTargets.IntersectWith(activeTargetIds);
        _isPaused = activeTargetIds.Length > 0 &&
            activeTargetIds.All(_pausedProfileTargets.Contains);
        _isOverlayVisible = activeTargetIds.Length == 0 ||
            activeTargetIds.All(targetId => !_hiddenProfileTargets.Contains(targetId));
    }

    private async ValueTask RestoreScopedControlStateAsync(
        IEngineRuntime engine,
        RuntimeProfileBinding binding,
        CancellationToken cancellationToken)
    {
        UpdateAggregateControlState(binding);
        RuntimeTargetBinding[] paused = binding.Targets.Where(target =>
            _pausedProfileTargets.Contains(target.ProfileTarget.TargetId)).ToArray();
        RuntimeTargetBinding[] hidden = binding.Targets.Where(target =>
            _hiddenProfileTargets.Contains(target.ProfileTarget.TargetId)).ToArray();
        if (paused.Length == binding.Targets.Count)
        {
            await engine.PauseAllAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (paused.Length > 0)
        {
            await RequireTargetScoped(engine).SetTargetsPausedAsync(
                paused.Select(target => target.TargetInstanceId).ToArray(),
                paused: true,
                cancellationToken).ConfigureAwait(false);
        }

        if (hidden.Length == binding.Targets.Count)
        {
            await engine.SetOverlayVisibleAsync(false, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (hidden.Length > 0)
        {
            await RequireTargetScoped(engine).SetTargetsOverlayVisibleAsync(
                hidden.Select(target => target.TargetInstanceId).ToArray(),
                visible: false,
                cancellationToken).ConfigureAwait(false);
        }
        UpdateAggregateControlState(binding);
    }

    private async ValueTask DisposeEngineAsync(bool preserveControlState = false)
    {
        IEngineRuntime? engine = _engine;
        _engine = null;
        _activeProfile = null;
        _activeBinding = null;
        _activeApplicationSettings = null;
        _activeCustomProviderIds.Clear();
        _isPaused = false;
        _isOverlayVisible = true;
        lock (_closedTargets) _closedTargets.Clear();
        if (!preserveControlState)
        {
            _pausedProfileTargets.Clear();
            _hiddenProfileTargets.Clear();
        }
        if (engine is not null)
        {
            engine.StatusChanged -= OnEngineStatusChanged;
            engine.TargetsChanged -= OnEngineTargetsChanged;
            engine.OcrResultReceived -= OnEngineOcrResultReceived;
            engine.TranslationOutputReceived -= OnEngineTranslationOutputReceived;
            engine.BudgetUpdated -= OnEngineBudgetUpdated;
            engine.DiagnosticRaised -= OnEngineDiagnosticRaised;
            await engine.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Subscribe(IEngineRuntime engine)
    {
        // A fresh engine instance means a fresh runtime epoch; the store adopts it from the first
        // live OCR/translation event so tokens still in flight from the previous instance are
        // rejected as stale rather than silently mixed into the new session's state.
        _epochPending = true;
        _ocrLogCounter = 0;
        engine.StatusChanged += OnEngineStatusChanged;
        engine.TargetsChanged += OnEngineTargetsChanged;
        engine.OcrResultReceived += OnEngineOcrResultReceived;
        engine.TranslationOutputReceived += OnEngineTranslationOutputReceived;
        engine.BudgetUpdated += OnEngineBudgetUpdated;
        engine.DiagnosticRaised += OnEngineDiagnosticRaised;
    }

    private void OnEngineStatusChanged(object? sender, EngineRuntimeStatusChange change)
    {
        _lastChange = change;
        if (change.Status is EngineRuntimeStatus.Starting or EngineRuntimeStatus.Stopped or EngineRuntimeStatus.Faulted)
            _eventHub.ClearTranslationProgress();
        _statusLog?.Record(new StatusEvent(
            change.OccurredAtUtc,
            "runtime.engine",
            change.ErrorCode ?? $"engine.status.{change.Status.ToString().ToLowerInvariant()}",
            "status.runtime.engine.lifecycle",
            change.ErrorCode is null
                ? StatusEventSeverity.Information
                : StatusEventSeverity.Error,
            new Dictionary<string, StatusArgument>
            {
                ["state"] = change.Status,
                ["searchedPathCount"] = change.SearchedPaths.Count,
                ["hostOrigin"] = StatusArgument.Id(change.HostOrigin),
            }));
        StatusChanged?.Invoke(this, change);
    }

    private void OnEngineTargetsChanged(object? sender, EngineTargetSnapshotEvent target)
    {
        TargetLifecycleEvent lifecycle = target.Lifecycle;
        if (lifecycle.Target.State == TargetLifecycleState.Closed)
        {
            _eventHub.RemoveTranslationProgress(lifecycle.Target.TargetInstanceId);
            lock (_closedTargets) _closedTargets.Add(lifecycle.Target.TargetInstanceId);
        }
        _statusLog?.Record(new StatusEvent(
            lifecycle.OccurredAtUtc,
            "runtime.capture",
            lifecycle.ErrorCode ?? $"capture.state.{lifecycle.Target.State}",
            "status.runtime.capture.lifecycle",
            lifecycle.ErrorCode is null
                ? StatusEventSeverity.Information
                : StatusEventSeverity.Warning,
            new Dictionary<string, StatusArgument>
            {
                ["targetId"] = lifecycle.Target.TargetId.Value,
                ["targetInstanceId"] = lifecycle.Target.TargetInstanceId.Value,
                ["state"] = lifecycle.Target.State,
                ["lifecycleSequence"] = lifecycle.LifecycleSequence,
                ["pixelWidth"] = lifecycle.Target.PixelWidth,
                ["pixelHeight"] = lifecycle.Target.PixelHeight,
                ["dpi"] = lifecycle.Target.Dpi,
                ["nativeErrorCode"] = lifecycle.NativeErrorCode,
            }));
        TargetsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEngineBudgetUpdated(object? sender, EngineBudgetEvent budget)
    {
        _capabilities.UpdateBudget(budget.Snapshot);
        double peakUtilization = budget.Snapshot.Pools
            .Where(pool => pool.Limit > 0)
            .Select(pool => (pool.Committed + pool.Reserved) / (double)pool.Limit)
            .DefaultIfEmpty(0)
            .Max();
        _statusLog?.Record(new StatusEvent(
            budget.Snapshot.CapturedAtUtc,
            "runtime.performance",
            "runtime.budget.updated",
            "status.runtime.performance.budget",
            StatusEventSeverity.Information,
            new Dictionary<string, StatusArgument>
            {
                ["runtimeEpoch"] = budget.Snapshot.RuntimeEpoch,
                ["snapshotRevision"] = budget.Snapshot.SnapshotRevision,
                ["poolCount"] = budget.Snapshot.Pools.Count,
                ["peakUtilization"] = peakUtilization,
            }));
    }

    private void OnEngineDiagnosticRaised(object? sender, EngineDiagnostic diagnostic)
    {
        var arguments = new Dictionary<string, StatusArgument>();
        if (diagnostic.TranslationProgress is { } progress)
        {
            arguments["translatedLines"] = progress.TranslatedLines;
            arguments["totalLines"] = progress.TotalLines;
            arguments["phase"] = progress.Phase;
            arguments["targetInstanceId"] = progress.TargetInstanceId.Value;
            arguments["regionId"] = progress.RegionId;
            if (progress.RetryAtUtc is { } retryAt) arguments["retryAtUtc"] = retryAt.ToUniversalTime();
        }
        if (diagnostic.Cause is not null) arguments["cause"] = StatusArgument.Id(diagnostic.Cause);
        _statusLog?.Record(new StatusEvent(
            diagnostic.OccurredAtUtc,
            "runtime.diagnostic",
            diagnostic.ErrorCode,
            "status.runtime.diagnostic",
            diagnostic.Severity >= RuntimeDiagnosticSeverity.Error
                ? StatusEventSeverity.Error
                : diagnostic.Severity >= RuntimeDiagnosticSeverity.Warning
                    ? StatusEventSeverity.Warning : StatusEventSeverity.Information,
            arguments));
        // Persistent JSONL logging above is unchanged; this additionally pushes the diagnostic onto
        // the in-memory hub so the (future) Activity page can render it without polling the log file.
        _eventHub.PublishDiagnosticRaised(new RuntimeDiagnosticRaised(
            diagnostic.ErrorCode,
            diagnostic.MessageKey,
            diagnostic.Severity,
            diagnostic.OccurredAtUtc) { TranslationProgress = diagnostic.TranslationProgress });
    }

    private void OnEngineOcrResultReceived(object? sender, EngineOcrResultEvent ocrEvent)
    {
        OcrResultSnapshot result = ocrEvent.Result;
        SourceGenerationToken source = result.ExecutionToken.Source;
        // Keep the first observations and periodic samples without persisting screen text.
        int observation = Interlocked.Increment(ref _ocrLogCounter);
        if (observation <= 3 || observation % 50 == 0 || result.TerminalErrorCode is not null)
            _statusLog?.Record(new StatusEvent(ocrEvent.OccurredAtUtc, "runtime.ocr",
                result.TerminalErrorCode ?? "ocr.result.received", "status.runtime.ocr.result",
                result.TerminalErrorCode is null ? StatusEventSeverity.Information : StatusEventSeverity.Error,
                new Dictionary<string, StatusArgument>
                {
                    ["targetInstanceId"] = source.TargetInstanceId.Value,
                    ["sourceGeneration"] = source.SourceGeneration,
                    ["lineCount"] = result.Lines.Count,
                    ["observationCount"] = observation,
                }));
        AdvanceEpochIfPending(source.RuntimeEpoch);

        RuntimeStateAdmission admission = _runtimeState.AdmitSourceGeneration(source);
        if (admission == RuntimeStateAdmission.Accepted)
        {
            _eventHub.PublishOcrRecognized(new LiveOcrRecognized(
                source.RuntimeEpoch,
                source.TargetInstanceId,
                source.Area,
                source.TextTrackId,
                source.SourceGeneration,
                source.ProfileRevision,
                result.Lines,
                result.ModelId,
                result.ModelVersion,
                result.IsStable,
                result.TerminalErrorCode,
                ocrEvent.OccurredAtUtc));
        }
        else
        {
            RecordAdmissionRejection(admission, "ocr");
        }
    }

    private void OnEngineTranslationOutputReceived(
        object? sender, EngineTranslationOutputEvent translationEvent)
    {
        TranslationOutput output = translationEvent.Output;
        ChannelExecutionToken channel = output.ExecutionToken.Channel;
        SourceGenerationToken source = channel.Source;
        AdvanceEpochIfPending(source.RuntimeEpoch);

        RuntimeStateAdmission admission = _runtimeState.AdmitTranslation(output);
        if (admission == RuntimeStateAdmission.Accepted)
        {
            _eventHub.PublishTranslationReceived(new LiveTranslationReceived(
                source.RuntimeEpoch,
                translationEvent.ProfileId,
                source.TargetInstanceId,
                source.Area,
                source.TextTrackId,
                output.ChannelId,
                channel.ChannelRunId,
                output.ImmutableSlotId,
                output.StageId,
                output.StageIndex,
                output.Attempt,
                output.Stage,
                output.Text,
                output.ProviderId,
                output.Latency,
                output.EstimatedCost,
                output.CostCurrency,
                output.CacheHit,
                output.StreamCompleted,
                output.FallbackFromProviderId,
                output.TerminalErrorCode,
                output.SupersededReason,
                translationEvent.OccurredAtUtc));
        }
        else
        {
            RecordAdmissionRejection(admission, "translation");
        }
    }

    private void AdvanceEpochIfPending(Guid runtimeEpoch)
    {
        if (!_epochPending)
        {
            return;
        }

        _runtimeState.AdvanceEpoch(runtimeEpoch);
        _epochPending = false;
    }

    private void RecordAdmissionRejection(RuntimeStateAdmission admission, string source)
    {
        _eventHub.RecordAdmissionRejected(admission);

        // Log at most one Trace status event per RejectionLogInterval rejections (this counts
        // rejections across both OCR and translation admission, which is deliberate: the point of
        // the throttle is to keep the JSONL log readable, not to log per-source-type bursts).
        int count = Interlocked.Increment(ref _rejectionLogCounter);
        if ((count - 1) % RejectionLogInterval != 0)
        {
            return;
        }

        _statusLog?.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "runtime.state",
            $"runtime.state.{admission}",
            "status.runtime.state.admissionRejected",
            StatusEventSeverity.Trace,
            new Dictionary<string, StatusArgument>
            {
                ["source"] = new StatusIdentifier(source),
                ["rejectionCount"] = count,
            }));
    }

    private IRuntimeTranslationRecordSink? CreateHistorySink(
        ProfileDocument profile,
        ApplicationSettings settings)
    {
        HistoryOptions historyOptions = RealHistoryService.CreateHistoryOptions(
            profile,
            settings.HistoryRetention);
        if (!historyOptions.Enabled)
        {
            return null;
        }
        return new RuntimeTranslationRecordSink(
            new HistoryRepository(_options.DatabasePath, historyOptions));
    }

    private static ProfileDocument ApplyApplicationPolicies(
        ProfileDocument profile,
        ApplicationSettings settings) =>
        settings.StrictOffline && !profile.StrictOffline
            ? profile with { StrictOffline = true }
            : profile;

    /// <summary>
    /// Checks the installed model files on the thread pool before the engine is built: the first
    /// check after a file changed reads it in full, and the engine factory looks the models up
    /// synchronously. The continuation stays on the pool, so the factory runs there too.
    /// </summary>
    private Task CheckLocalModelsAsync(CancellationToken cancellationToken) =>
        _localModels?.GetSnapshotAsync(cancellationToken) ?? Task.CompletedTask;

    private async Task EnsureProviderReadinessAsync(
        ProfileDocument profile,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ProviderReadinessStatus> statuses =
            await ProfileProviderReadiness.EvaluateAsync(
                ProfileProviderReadiness.GetRequiredProviderIds(profile),
                ProfileProviderReadiness.GetCatalog(_customRestAdapters),
                _secrets,
                cancellationToken).ConfigureAwait(false);
        ProviderReadinessStatus[] unavailable = [.. statuses.Where(status => !status.IsReady)];
        if (unavailable.Length > 0)
        {
            throw new EngineStartException(
                "providerNotReady",
                string.Join(", ", unavailable.Select(status => status.DisplayName)));
        }
    }

    private static bool RequiresEngineRebuild(
        ProfileDocument previousProfile,
        ProfileDocument updatedProfile,
        ApplicationSettings? previousSettings,
        ApplicationSettings updatedSettings,
        bool customProviderCatalogChanged = false)
    {
        if (previousSettings is null || customProviderCatalogChanged ||
            previousProfile.StrictOffline != updatedProfile.StrictOffline ||
            previousProfile.History != updatedProfile.History ||
            EngineRuntimeComposition.UsesPersistentTranslationMemory(previousProfile) !=
                EngineRuntimeComposition.UsesPersistentTranslationMemory(updatedProfile) ||
            !EngineRuntimeComposition.ReferencedLocalProviderIds(previousProfile)
                .SetEquals(EngineRuntimeComposition.ReferencedLocalProviderIds(updatedProfile)) ||
            !EngineRuntimeComposition.PrimaryLocalProviderIds(previousProfile)
                .SetEquals(EngineRuntimeComposition.PrimaryLocalProviderIds(updatedProfile)))
        {
            return true;
        }

        return previousSettings.StrictOffline != updatedSettings.StrictOffline ||
            previousSettings.HistoryRetention != updatedSettings.HistoryRetention ||
            previousSettings.PerformancePreset != updatedSettings.PerformancePreset ||
            previousSettings.ReducedMotion != updatedSettings.ReducedMotion ||
            previousSettings.OcrBackend != updatedSettings.OcrBackend ||
            !DictionaryEqual(
                previousSettings.EffectiveProviderEndpoints,
                updatedSettings.EffectiveProviderEndpoints) ||
            !DictionaryEqual(
                previousSettings.EffectiveProviderModels,
                updatedSettings.EffectiveProviderModels) ||
            !DictionaryEqual(
                previousSettings.EffectiveProviderReasoningEfforts,
                updatedSettings.EffectiveProviderReasoningEfforts);
    }

    private HashSet<string> CurrentCustomProviderIds() =>
        _customRestAdapters is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : _customRestAdapters.GetCatalogProviders()
                .Select(provider => provider.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool DictionaryEqual(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right) =>
        left.Count == right.Count && left.All(pair =>
            right.TryGetValue(pair.Key, out string? value) &&
            string.Equals(pair.Value, value, StringComparison.Ordinal));

    private static bool DictionaryEqual(
        IReadOnlyDictionary<string, Contracts.Translation.ModelReasoningEffort> left,
        IReadOnlyDictionary<string, Contracts.Translation.ModelReasoningEffort> right) =>
        left.Count == right.Count && left.All(pair =>
            right.TryGetValue(pair.Key, out Contracts.Translation.ModelReasoningEffort value) &&
            pair.Value == value);

    private async Task<RuntimeProfileBinding> ResolveBindingAsync(
        ProfileDocument profile,
        CancellationToken cancellationToken)
    {
        ProfileTarget[] enabled = profile.Targets.Where(target => target.Enabled).ToArray();
        if (enabled.Length == 0)
        {
            throw new EngineStartException("noEnabledTargets", profile.Name);
        }

        CaptureProbeResult probe = await _captureProbe
            .ProbeAsync(new CaptureProbeRequest(NameFilter: null), cancellationToken)
            .ConfigureAwait(false);
        Contracts.Translation.GlossaryEntry[] glossary = ProfileDocumentData.ReadTranslationGlossary(profile);
        var runOptions = ProfileTranslationFactory.CreateRunOptions(
            profile,
            scene: null,
            speaker: null,
            recentSource: [],
            recentTranslation: [],
            EngineRuntimeComposition.AttemptTimeout,
            EngineRuntimeComposition.MaximumOutputCharacters,
            EngineRuntimeComposition.MaximumOutputTokens,
            glossary);

        long commandRevision = 1;
        var bindings = new List<RuntimeTargetBinding>(enabled.Length);
        foreach (ProfileTarget target in enabled)
        {
            if (target.Kind == CaptureTargetKind.DesktopFixedRegion)
            {
                OverlayPixelRect region = target.DesktopRegion ??
                    throw new EngineStartException("desktopRegionRequired", target.Name);
                bindings.Add(new RuntimeTargetBinding(
                    target,
                    new TargetInstanceId(Guid.NewGuid()),
                    nativeHandle: 0,
                    desktopRegion: region,
                    region.Width,
                    region.Height,
                    commandRevision++,
                    configurationRevision: 1,
                    runOptions));
                continue;
            }

            CaptureProbeTarget resolved = ResolveTarget(target, probe.Targets);
            bindings.Add(new RuntimeTargetBinding(
                target,
                new TargetInstanceId(Guid.NewGuid()),
                resolved.NativeHandle,
                desktopRegion: null,
                resolved.PixelWidth,
                resolved.PixelHeight,
                commandRevision++,
                configurationRevision: 1,
                runOptions));
        }

        return new RuntimeProfileBinding(profile, profileRevision: 1, bindings);
    }

    private static bool TryCreateHotBinding(
        ProfileDocument profile,
        RuntimeProfileBinding current,
        out RuntimeProfileBinding? updated)
    {
        ProfileTarget[] enabled = profile.Targets.Where(target => target.Enabled).ToArray();
        if (profile.ProfileId != current.Profile.ProfileId ||
            enabled.Length != current.Targets.Count ||
            !enabled.Select(target => target.TargetId).ToHashSet()
                .SetEquals(current.Targets.Select(target => target.ProfileTarget.TargetId)))
        {
            updated = null;
            return false;
        }

        Contracts.Translation.GlossaryEntry[] glossary = ProfileDocumentData.ReadTranslationGlossary(profile);
        TranslationRunOptions runOptions =
            ProfileTranslationFactory.CreateRunOptions(
                profile,
                scene: null,
                speaker: null,
                recentSource: [],
                recentTranslation: [],
                EngineRuntimeComposition.AttemptTimeout,
                EngineRuntimeComposition.MaximumOutputCharacters,
                EngineRuntimeComposition.MaximumOutputTokens,
                glossary);
        long profileRevision = checked(current.ProfileRevision + 1);
        var targets = new List<RuntimeTargetBinding>(enabled.Length);
        foreach (ProfileTarget target in enabled)
        {
            RuntimeTargetBinding existing = current.Targets.Single(item =>
                item.ProfileTarget.TargetId == target.TargetId);
            if (target.Kind != existing.ProfileTarget.Kind ||
                target.MachineBinding != existing.ProfileTarget.MachineBinding)
            {
                updated = null;
                return false;
            }
            targets.Add(new RuntimeTargetBinding(
                target,
                existing.TargetInstanceId,
                existing.NativeHandle,
                existing.DesktopRegion,
                existing.TargetPixelWidth,
                existing.TargetPixelHeight,
                existing.CommandRevision,
                checked(existing.ConfigurationRevision + 1),
                runOptions));
        }
        updated = new RuntimeProfileBinding(profile, profileRevision, targets);
        return true;
    }

    // Matching lives in CaptureTargetResolver so the profile list's "target matched" badge and this
    // binding cannot disagree; what belongs here is only what to do when the match fails.
    private static CaptureProbeTarget ResolveTarget(
        ProfileTarget target,
        IReadOnlyList<CaptureProbeTarget> candidates) =>
        target.Kind is CaptureTargetKind.Window or CaptureTargetKind.Display
            ? CaptureTargetResolver.Find(target, candidates) ?? throw new EngineStartException(
                "targetNotFound", CaptureTargetResolver.WantedName(target))
            : throw new EngineStartException("targetKindUnsupported", target.Kind.ToString());

    private static (string Health, Controls.StatusSeverity Severity) Describe(
        TargetLifecycleState state) => state switch
    {
        TargetLifecycleState.Running or TargetLifecycleState.RunningWithCaptureBorder =>
            (nameof(TargetLifecycleState.Running), Controls.StatusSeverity.Success),
        TargetLifecycleState.Available or TargetLifecycleState.WaitingForMatch =>
            (state.ToString(), Controls.StatusSeverity.Info),
        TargetLifecycleState.DeviceLost or TargetLifecycleState.Closed =>
            (state.ToString(), Controls.StatusSeverity.Critical),
        _ => (state.ToString(), Controls.StatusSeverity.Warning),
    };
}

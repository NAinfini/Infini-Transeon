using System.Diagnostics;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Scheduling;
using InfiniTranseon.Core.Storage;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Runtime;

public interface IRuntimeOverlaySink
{
    ValueTask ApplyAsync(OverlayDesiredState state, CancellationToken cancellationToken);
}

public interface IRuntimeSpeechSink
{
    /// <summary>Starts reading the line aloud; throws with the host's error code when it cannot.</summary>
    ValueTask SpeakAsync(RuntimeSpeechRequest request, CancellationToken cancellationToken);
}

public interface IRuntimeTranslationRecordSink
{
    /// <summary>
    /// Records one source generation and everything the channels produced for it. The region name
    /// travels with the record because the profile it came from is free to rename or delete that
    /// region afterwards, and a history entry has to keep saying where its text was read.
    /// </summary>
    ValueTask SaveAsync(
        Guid profileId,
        TextGeneration source,
        string regionName,
        IReadOnlyList<TranslationOutput> outputs,
        CancellationToken cancellationToken);
}

public interface IRuntimeTranslationSessionSink
{
    void ProfileStopped(Guid profileId);
}

public interface IRuntimeTranslationPipeline : IAsyncDisposable
{
    void Register(RuntimeTranslationTarget target);
    ValueTask ReplaceAsync(
        RuntimeTranslationTarget target,
        CancellationToken cancellationToken) =>
        ValueTask.FromException(
            new EngineRuntimeUnsupportedOperationException("replaceProfile"));
    void Unregister(TargetInstanceId targetInstanceId);

    /// <summary>
    /// Takes the captured frame's current pixel size (a resized window, a DPI or monitor change)
    /// so overlay geometry is placed in the frame the engine is drawing over.
    /// </summary>
    void UpdateTargetSize(TargetInstanceId targetInstanceId, int pixelWidth, int pixelHeight);
    ValueTask EnqueueAsync(OcrResultSnapshot result, CancellationToken cancellationToken);
    Task DrainAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Clears the held result of every <see cref="RegionTriggerMode.OnHotkey"/> region and
    /// returns how many regions were cleared. Continuous regions are left alone.
    /// </summary>
    ValueTask<int> DismissOnDemandAsync(CancellationToken cancellationToken) =>
        ValueTask.FromException<int>(
            new EngineRuntimeUnsupportedOperationException("dismissOnDemand"));

    /// <summary>
    /// Shows or hides the in-game history panel on every target and returns whether it is now
    /// shown.
    /// </summary>
    ValueTask<bool> ToggleHistoryPanelAsync(CancellationToken cancellationToken) =>
        ValueTask.FromException<bool>(
            new EngineRuntimeUnsupportedOperationException("toggleHistoryPanel"));

    /// <summary>The running profile's recent translated source texts, newest first.</summary>
    IReadOnlyList<string> RecentSourceText(Guid profileId) =>
        throw new EngineRuntimeUnsupportedOperationException("recentSourceText");

    /// <summary>
    /// Reads the last spoken translation aloud again. Returns false when no line was spoken yet
    /// or the host could not speak (that failure is reported like any other).
    /// </summary>
    ValueTask<bool> ReplaySpeechAsync(CancellationToken cancellationToken) =>
        ValueTask.FromException<bool>(
            new EngineRuntimeUnsupportedOperationException("replaySpeech"));
}

/// <summary>
/// Optional target-scoped control implemented by pipelines that can stop accepting work for a
/// bounded set of active targets and cancel the translations already in flight for those targets.
/// An empty selection is invalid; callers must preserve the distinction between "all" and
/// "explicitly no targets".
/// </summary>
public interface ITargetScopedRuntimeTranslationPipeline
{
    ValueTask SetTargetsPausedAsync(
        IReadOnlyCollection<TargetInstanceId> targetInstanceIds,
        bool paused,
        CancellationToken cancellationToken);
}

public interface IReplayableRuntimeTranslationPipeline
{
    ValueTask<RuntimeVisibleReplayResult> ReplayVisibleAsync(
        IReadOnlyCollection<TargetInstanceId> targetInstanceIds,
        CancellationToken cancellationToken);
}

public sealed record RuntimeVisibleReplayResult(int ReplayedTargetCount, int WaitingTargetCount);

/// <summary>Exposes the exact outcome of the most recent hot profile replay.</summary>
public interface ITranslationGroupReplayResultSource
{
    RuntimeVisibleReplayResult? LastTranslationGroupReplay { get; }
}

public sealed class RuntimeEngineHostOverlaySink : IRuntimeOverlaySink
{
    private readonly IRuntimeEngineHostSession _session;
    private readonly TimeSpan _timeout;

    public RuntimeEngineHostOverlaySink(IRuntimeEngineHostSession session, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _session = session;
        _timeout = timeout;
    }

    public async ValueTask ApplyAsync(
        OverlayDesiredState state,
        CancellationToken cancellationToken)
    {
        RuntimeOverlayAcknowledgement acknowledgement = await _session.ApplyOverlayAsync(
            state, _timeout, cancellationToken).ConfigureAwait(false);
        if (!acknowledgement.Accepted)
            throw new InvalidOperationException(
                acknowledgement.ErrorCode ?? "overlay.runtime.rejected");
    }
}

public sealed class RuntimeEngineHostSpeechSink : IRuntimeSpeechSink
{
    private readonly IRuntimeEngineHostSession _session;
    private readonly TimeSpan _timeout;

    public RuntimeEngineHostSpeechSink(IRuntimeEngineHostSession session, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _session = session;
        _timeout = timeout;
    }

    public async ValueTask SpeakAsync(RuntimeSpeechRequest request, CancellationToken cancellationToken)
    {
        string? errorCode = await _session.SpeakAsync(request, _timeout, cancellationToken)
            .ConfigureAwait(false);
        if (errorCode is not null) throw new InvalidOperationException(errorCode);
    }
}

public sealed record RuntimeTranslationTarget
{
    public RuntimeTranslationTarget(
        Guid runtimeEpoch,
        TargetInstanceId targetInstanceId,
        CaptureTargetId captureTargetId,
        long profileRevision,
        ProfileDocument profile,
        ProfileTarget profileTarget,
        int targetPixelWidth,
        int targetPixelHeight,
        TranslationRunOptions runOptions,
        bool reducedMotion = false)
    {
        if (runtimeEpoch == Guid.Empty)
            throw new ArgumentException("Runtime epoch cannot be empty.", nameof(runtimeEpoch));
        ArgumentNullException.ThrowIfNull(targetInstanceId);
        ArgumentNullException.ThrowIfNull(captureTargetId);
        ArgumentOutOfRangeException.ThrowIfLessThan(profileRevision, 1);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(profileTarget);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetPixelWidth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targetPixelWidth, 16_384);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetPixelHeight, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targetPixelHeight, 16_384);
        ArgumentNullException.ThrowIfNull(runOptions);
        if (runOptions.ProfileId != profile.ProfileId ||
            captureTargetId.Value != profileTarget.TargetId)
            throw new ArgumentException("Translation target does not match its profile identities.");
        RuntimeEpoch = runtimeEpoch;
        TargetInstanceId = targetInstanceId;
        CaptureTargetId = captureTargetId;
        ProfileRevision = profileRevision;
        Profile = profile;
        ProfileTarget = profileTarget;
        TargetPixelWidth = targetPixelWidth;
        TargetPixelHeight = targetPixelHeight;
        RunOptions = runOptions;
        ReducedMotion = reducedMotion;
    }

    public Guid RuntimeEpoch { get; }
    public TargetInstanceId TargetInstanceId { get; }
    public CaptureTargetId CaptureTargetId { get; }
    public long ProfileRevision { get; }
    public ProfileDocument Profile { get; }
    public ProfileTarget ProfileTarget { get; }
    public int TargetPixelWidth { get; }
    public int TargetPixelHeight { get; }
    public TranslationRunOptions RunOptions { get; }
    public bool ReducedMotion { get; }

    public RuntimeTranslationTarget WithPixelSize(int pixelWidth, int pixelHeight) => new(
        RuntimeEpoch, TargetInstanceId, CaptureTargetId, ProfileRevision, Profile, ProfileTarget,
        pixelWidth, pixelHeight, RunOptions, ReducedMotion);
}

public sealed record RuntimePipelineFailure(
    string ErrorCode,
    TargetInstanceId? TargetInstanceId,
    TextTrackId? TextTrackId,
    Exception Exception);

public sealed class RuntimeTranslationPipeline :
    IRuntimeTranslationPipeline,
    ITargetScopedRuntimeTranslationPipeline,
    IReplayableRuntimeTranslationPipeline
{
    private readonly record struct ExecutionKey(Guid TargetInstanceId, Guid RegionId);

    private sealed class ActiveExecution(CancellationTokenSource cancellation, TextGeneration generation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
        public Task Completion { get; set; } = Task.CompletedTask;
        public TextGeneration Generation { get; set; } = generation;
        public TextGeneration? Pending { get; set; }
        public DateTimeOffset? RetryAtUtc { get; set; }
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _overlayWrites = new(1, 1);
    private readonly TranslationOrchestrator _orchestrator;
    private readonly IRuntimeOverlaySink _overlay;
    private readonly OcrTextGenerationGate _textGate;
    private readonly Func<RuntimePipelineFailure, CancellationToken, ValueTask> _failure;
    private readonly IRuntimeTranslationRecordSink? _records;
    private readonly ITranslationDegradationPolicy? _degradationPolicy;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _activity;
    private readonly Action<RuntimeTranslationProgress>? _progress;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<Guid, RuntimeTranslationTarget> _targets = [];
    private readonly Dictionary<Guid, OverlayStateCoordinator> _overlays = [];
    private readonly Dictionary<ExecutionKey, ActiveExecution> _executions = [];
    private readonly HashSet<ActiveExecution> _workers = [];
    private readonly Dictionary<ExecutionKey, OcrResultSnapshot> _visibleOcr = [];
    private readonly Dictionary<ExecutionKey, IncrementalTranslationRegion> _incremental = [];
    private readonly HashSet<Guid> _pausedTargets = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _droppedLinesReported = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _codeLinesReported = new();
    private readonly Dictionary<(Guid Target, string Code), ObserverFailure> _observerFailures = [];
    private readonly RuntimeTranslationContextLedger _contextLedger = new();
    private readonly RecentTranslationBuffer _recent = new();
    private bool _historyPanelVisible;
    private readonly IRuntimeSpeechSink? _speech;
    private RuntimeSpeechRequest? _lastSpeech;
    private string? _speechFailure;
    private int _disposed;

    public RuntimeTranslationPipeline(
        TranslationOrchestrator orchestrator,
        IRuntimeOverlaySink overlay,
        OcrTextGenerationGate textGate,
        Func<RuntimePipelineFailure, CancellationToken, ValueTask> failure,
        IRuntimeTranslationRecordSink? records = null,
        TimeProvider? timeProvider = null,
        ITranslationDegradationPolicy? degradationPolicy = null,
        Action<string>? activity = null,
        Action<RuntimeTranslationProgress>? progress = null,
        IRuntimeSpeechSink? speech = null)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(textGate);
        ArgumentNullException.ThrowIfNull(failure);
        _orchestrator = orchestrator;
        _overlay = overlay;
        _textGate = textGate;
        _failure = failure;
        _records = records;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _degradationPolicy = degradationPolicy;
        _activity = activity;
        _progress = progress;
        _speech = speech;
    }

    public void Register(RuntimeTranslationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_gate)
        {
            if (!_targets.TryAdd(target.TargetInstanceId.Value, target))
                throw new InvalidOperationException("pipeline.targetAlreadyRegistered");
            _overlays.Add(
                target.TargetInstanceId.Value,
                new OverlayStateCoordinator(
                    target.RuntimeEpoch, target.TargetInstanceId, _timeProvider));
        }
    }

    public async ValueTask ReplaceAsync(
        RuntimeTranslationTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        OverlayStateCoordinator coordinator;
        ActiveExecution[] cancelled;
        var held = new HashSet<Guid>();
        lock (_gate)
        {
            if (!_targets.TryGetValue(
                    target.TargetInstanceId.Value,
                    out RuntimeTranslationTarget? previous) ||
                !_overlays.TryGetValue(target.TargetInstanceId.Value, out coordinator!))
            {
                throw new InvalidOperationException("pipeline.targetNotRegistered");
            }
            if (previous.RuntimeEpoch != target.RuntimeEpoch ||
                previous.CaptureTargetId != target.CaptureTargetId ||
                target.ProfileRevision <= previous.ProfileRevision)
            {
                throw new InvalidOperationException("pipeline.targetReplacementInvalid");
            }
            // What is on screen stays there until the visible text, replayed under the new profile,
            // is ready; a region the new profile no longer translates goes now.
            foreach ((ExecutionKey key, OcrResultSnapshot snapshot) in _visibleOcr)
                if (key.TargetInstanceId == target.TargetInstanceId.Value &&
                    ResolveRegion(target.ProfileTarget, snapshot.ExecutionToken.Source.Area) is
                        { Enabled: true, TranslationEnabled: true })
                    held.Add(key.RegionId);

            ExecutionKey[] keys = _executions.Keys
                .Where(key => key.TargetInstanceId == target.TargetInstanceId.Value)
                .ToArray();
            var active = new List<ActiveExecution>(keys.Length);
            foreach (ExecutionKey key in keys)
            {
                if (_executions.Remove(key, out ActiveExecution? execution))
                {
                    execution.Cancellation.Cancel();
                    active.Add(execution);
                }
            }
            cancelled = active.ToArray();
            foreach (ExecutionKey key in _incremental.Keys.Where(key =>
                         key.TargetInstanceId == target.TargetInstanceId.Value).ToArray())
                _incremental.Remove(key);
            // A target that has drawn nothing yet (just restarted) has no regions to reset.
            foreach (var region in coordinator.SnapshotOrNull()?.Regions ?? [])
                _progress?.Invoke(new(target.RuntimeEpoch, target.TargetInstanceId, region.RegionId,
                    TranslationFlowPhase.Scanning, 0, 0, null));
            _targets[target.TargetInstanceId.Value] = target;
            _textGate.Clear(target.TargetInstanceId);
        }

        try
        {
            await Task.WhenAll(cancelled.Select(item => item.Task))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            cancelled.All(item => item.Cancellation.IsCancellationRequested) &&
            !cancellationToken.IsCancellationRequested)
        {
        }

        if (coordinator.Hold(held.Contains, out OverlayDesiredState? removed))
            await ApplyOverlayAsync(removed!, cancellationToken).ConfigureAwait(false);
    }

    public void Unregister(TargetInstanceId targetInstanceId)
    {
        ArgumentNullException.ThrowIfNull(targetInstanceId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Guid? stoppedProfile = null;
        lock (_gate)
        {
            if (!_targets.Remove(targetInstanceId.Value, out RuntimeTranslationTarget? removed)) return;
            _overlays.Remove(targetInstanceId.Value);
            _textGate.Clear(targetInstanceId);
            _pausedTargets.Remove(targetInstanceId.Value);
            foreach (ExecutionKey key in _visibleOcr.Keys
                         .Where(key => key.TargetInstanceId == targetInstanceId.Value).ToArray())
            {
                _visibleOcr.Remove(key);
                _incremental.Remove(key);
            }
            ExecutionKey[] keys = _executions.Keys
                .Where(key => key.TargetInstanceId == targetInstanceId.Value)
                .ToArray();
            foreach (ExecutionKey key in keys)
            {
                if (_executions.Remove(key, out ActiveExecution? execution))
                    execution.Cancellation.Cancel();
            }
            if (!_targets.Values.Any(target => target.Profile.ProfileId == removed.Profile.ProfileId))
                stoppedProfile = removed.Profile.ProfileId;
        }
        if (stoppedProfile is Guid profileId && _records is IRuntimeTranslationSessionSink session)
            session.ProfileStopped(profileId);
        if (stoppedProfile is Guid clearedProfileId)
        {
            _contextLedger.Clear(clearedProfileId);
            _recent.Clear(clearedProfileId);
        }
    }

    public void UpdateTargetSize(TargetInstanceId targetInstanceId, int pixelWidth, int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(targetInstanceId);
        lock (_gate)
        {
            if (!_targets.TryGetValue(targetInstanceId.Value, out RuntimeTranslationTarget? current) ||
                (current.TargetPixelWidth == pixelWidth && current.TargetPixelHeight == pixelHeight)) return;
            _targets[targetInstanceId.Value] = current.WithPixelSize(pixelWidth, pixelHeight);
            // Text that only scaled with the frame keeps its normalized bounds, so the gate would
            // hold back the next observation and leave the overlay at the old pixel size.
            _textGate.Clear(targetInstanceId);
        }
    }

    public async ValueTask<RuntimeVisibleReplayResult> ReplayVisibleAsync(
        IReadOnlyCollection<TargetInstanceId> targetInstanceIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targetInstanceIds);
        TargetInstanceId[] targets = targetInstanceIds.ToArray();
        if (targets.Length == 0)
            throw new ArgumentException("At least one target is required.", nameof(targetInstanceIds));
        OcrResultSnapshot[] snapshots;
        int waiting = 0;
        lock (_gate)
        {
            var replay = new List<OcrResultSnapshot>();
            foreach (TargetInstanceId targetId in targets)
            {
                if (!_targets.TryGetValue(targetId.Value, out RuntimeTranslationTarget? target))
                {
                    waiting++;
                    continue;
                }
                OcrResultSnapshot[] targetSnapshots = _visibleOcr
                    .Where(item => item.Key.TargetInstanceId == targetId.Value)
                    .Select(item => RebindProfileRevision(item.Value, target.ProfileRevision))
                    .ToArray();
                if (targetSnapshots.Length == 0) waiting++;
                replay.AddRange(targetSnapshots);
            }
            snapshots = replay.ToArray();
        }
        foreach (OcrResultSnapshot snapshot in snapshots)
            await EnqueueCoreAsync(snapshot, cancellationToken)
                .ConfigureAwait(false);
        return new RuntimeVisibleReplayResult(targets.Length - waiting, waiting);
    }

    public async ValueTask SetTargetsPausedAsync(
        IReadOnlyCollection<TargetInstanceId> targetInstanceIds,
        bool paused,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targetInstanceIds);
        cancellationToken.ThrowIfCancellationRequested();
        TargetInstanceId[] targets = targetInstanceIds.ToArray();
        if (targets.Length is < 1 or > 128 ||
            targets.Any(target => target is null || target.Value == Guid.Empty) ||
            targets.Distinct().Count() != targets.Length)
        {
            throw new ArgumentException(
                "Target-scoped pause requires unique, non-empty target identities.",
                nameof(targetInstanceIds));
        }

        ActiveExecution[] cancelled = [];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            HashSet<Guid> targetIds = targets.Select(target => target.Value).ToHashSet();
            if (paused)
            {
                _pausedTargets.UnionWith(targetIds);
                ExecutionKey[] keys = _executions.Keys
                    .Where(key => targetIds.Contains(key.TargetInstanceId))
                    .ToArray();
                var active = new List<ActiveExecution>(keys.Length);
                foreach (ExecutionKey key in keys)
                {
                    if (_executions.Remove(key, out ActiveExecution? execution))
                    {
                        execution.Cancellation.Cancel();
                        active.Add(execution);
                    }
                }
                cancelled = active.ToArray();
            }
            else
            {
                _pausedTargets.ExceptWith(targetIds);
                foreach (var id in targets) _textGate.Clear(id);
            }
        }

        if (cancelled.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(cancelled.Select(execution => execution.Task))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            cancelled.All(execution => execution.Cancellation.IsCancellationRequested) &&
            !cancellationToken.IsCancellationRequested)
        {
        }
    }

    public ValueTask EnqueueAsync(
        OcrResultSnapshot result,
        CancellationToken cancellationToken) =>
        EnqueueCoreAsync(result, cancellationToken);

    private async ValueTask EnqueueCoreAsync(
        OcrResultSnapshot result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        SourceGenerationToken source = result.ExecutionToken.Source;
        RuntimeTranslationTarget? target;
        OverlayStateCoordinator? coordinator;
        bool paused;
        lock (_gate)
        {
            _targets.TryGetValue(source.TargetInstanceId.Value, out target);
            _overlays.TryGetValue(source.TargetInstanceId.Value, out coordinator);
            paused = _pausedTargets.Contains(source.TargetInstanceId.Value);
        }
        if (paused) return;
        if (target is null || coordinator is null)
        {
            await ReportAsync(
                "pipeline.targetNotRegistered", source, new InvalidOperationException(
                    "OCR result target is not registered."), cancellationToken).ConfigureAwait(false);
            return;
        }
        if (source.RuntimeEpoch != target.RuntimeEpoch ||
            source.ProfileRevision != target.ProfileRevision)
        {
            await ReportAsync(
                "pipeline.staleSource", source, new InvalidOperationException(
                    "OCR result belongs to a stale runtime or profile revision."),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        ProfileRegion? region;
        try { region = ResolveRegion(target.ProfileTarget, source.Area); }
        catch (Exception exception)
        {
            await ReportAsync("pipeline.regionInvalid", source, exception, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (region is null)
        {
            await ReportAsync(
                "pipeline.regionNotRegistered", source, new InvalidOperationException(
                    "OCR result region is not registered."), cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!region.Enabled) return;
        if (result.TerminalErrorCode is string ocrError)
        {
            await ReportAsync(ocrError, source, new OcrTextGenerationException(ocrError),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (source.Area.Kind == CaptureAreaKind.RemainingArea)
        {
            TextLine[] filtered = result.Lines.Where(line =>
                !target.ProfileTarget.Regions.Any(explicitRegion =>
                    explicitRegion.Enabled && OverlapFraction(
                        line.Bounds, explicitRegion.Bounds) >= 0.5)).ToArray();
            result = result with { Lines = Array.AsReadOnly(filtered) };
        }

        TextGeneration? generation;
        bool cleared;
        try
        {
            bool ready = _textGate.TryCreate(
                result,
                target.CaptureTargetId,
                region,
                _timeProvider.GetUtcNow(),
                Stopwatch.GetTimestamp(),
                source.SourceGeneration,
                out generation,
                out cleared);
            if (!ready || generation is null)
            {
                if (cleared)
                    await ClearOverlayAsync(
                        target, region, coordinator, source, cancellationToken)
                        .ConfigureAwait(false);
                return;
            }
        }
        catch (OcrTextGenerationException exception)
        {
            await ReportAsync(exception.Code, source, exception, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            await ReportAsync("pipeline.ocrPostProcessingFailed", source, exception,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // A region holding more lines than its overlay carries translates the first ones in reading
        // order; that it left the rest is reported once per region.
        if (generation.DroppedLineCount > 0 && _droppedLinesReported.TryAdd(region.RegionId, 0))
            await ReportAsync("pipeline.ocr.linesOverOverlayLimit", source, new InvalidOperationException(
                $"{generation.DroppedLineCount} OCR lines past the overlay's " +
                $"{RuntimeOverlayDesiredStatePayloadCodec.MaxLinesPerSlot} lines per region are not translated."),
                cancellationToken).ConfigureAwait(false);
        // Code is left as it is on screen; that a region holds some is noted once per region.
        if (generation.CodeLineCount > 0 && _codeLinesReported.TryAdd(region.RegionId, 0))
            _activity?.Invoke("pipeline.ocr.codeLinesLeftUntranslated");

        _contextLedger.ObserveRole(
            target.Profile.ProfileId,
            region.ContextRole,
            generation.SourceText);
        if (!region.TranslationEnabled) return;

        IReadOnlyList<TranslationChannelDefinition> channels;
        try { channels = ProfileTranslationFactory.CreateChannels(target.Profile, region); }
        catch (Exception exception)
        {
            await ReportAsync("pipeline.channelsInvalid", source, exception, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (_degradationPolicy?.ShouldPauseOptionalRefinement(region.RegionId) == true)
        {
            channels = channels.Select(channel => channel with
            {
                RefinementSteps = Array.Empty<RefinementStepDefinition>(),
            }).ToArray();
        }
        Guid displayRegionId = source.Area.Kind == CaptureAreaKind.UserRegion
            ? region.RegionId
            : source.TextTrackId.Value;
        var key = new ExecutionKey(target.TargetInstanceId.Value, displayRegionId);
        OverlayDesiredState? retained = null;
        lock (_gate)
        {
            if (!_targets.TryGetValue(key.TargetInstanceId, out var current) ||
                current.ProfileRevision != target.ProfileRevision || _pausedTargets.Contains(key.TargetInstanceId)) return;
            _visibleOcr[key] = result;
            // Preserve-lines is the independent-label mode. Paragraph/multi-channel modes
            // retain their whole-text semantics and their normal slot layout.
            bool incremental = region.LineBreakMode == LineBreakMode.PreserveLines && channels.Count == 1;
            bool sourceChanged = true;
            if (incremental)
            {
                if (!_incremental.TryGetValue(key, out var content))
                    _incremental[key] = content = new IncrementalTranslationRegion(generation, channels[0].Cache.MemoryEnabled);
                else
                    sourceChanged = content.Latest.SourceText != generation.SourceText;
                content.Update(generation, result.ExecutionToken.IsManual);
                retained = content.Present(coordinator, displayRegionId, target, region, channels);
                PublishProgress(content, displayRegionId, _executions.ContainsKey(key), channels);
                if (!_executions.ContainsKey(key) && content.NextWorkAt(channels, _timeProvider.GetUtcNow()) is not null)
                    sourceChanged = true;
            }
            if (sourceChanged || result.ExecutionToken.IsManual)
            {
                if (_executions.TryGetValue(key, out ActiveExecution? previous) && incremental &&
                    !result.ExecutionToken.IsManual && _incremental[key].SharesSceneWith(previous.Generation))
                {
                    // One active batch plus one latest snapshot. OCR can keep observing while
                    // the provider finishes; intermediate screen versions never form a backlog.
                    previous.Pending = generation.SourceText == previous.Generation.SourceText ? null : generation;
                }
                else
                {
                    if (_executions.Remove(key, out ActiveExecution? cancelled)) cancelled.Cancellation.Cancel();
                    var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    var execution = new ActiveExecution(linked, generation);
                    execution.Task = RunDeferredAsync(key, execution, target, region, coordinator, generation, channels);
                    _executions.Add(key, execution);
                    _workers.Add(execution);
                    execution.Completion = ObserveCompletionAsync(key, execution);
                }
            }
        }
        if (retained is not null)
        {
            try { await ApplyOverlayAsync(retained, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                await ReportOverlayFailureAsync(source, exception, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask ClearOverlayAsync(
        RuntimeTranslationTarget target,
        ProfileRegion region,
        OverlayStateCoordinator coordinator,
        SourceGenerationToken source,
        CancellationToken cancellationToken)
    {
        Guid displayRegionId = source.Area.Kind == CaptureAreaKind.UserRegion
            ? region.RegionId
            : source.TextTrackId.Value;
        var key = new ExecutionKey(target.TargetInstanceId.Value, displayRegionId);
        lock (_gate)
        {
            _visibleOcr.Remove(key);
            if (_incremental.TryGetValue(key, out var content))
            {
                content.ClearVisible();
                PublishProgress(content, displayRegionId, false, ProfileTranslationFactory.CreateChannels(target.Profile, region));
            }
            else _progress?.Invoke(new(source.RuntimeEpoch, source.TargetInstanceId, displayRegionId,
                TranslationFlowPhase.Scanning, 0, 0, null));
            if (_executions.Remove(key, out ActiveExecution? execution))
                execution.Cancellation.Cancel();
        }

        try
        {
            if (coordinator.RemoveRegion(displayRegionId, out OverlayDesiredState? state))
                await ApplyOverlayAsync(state!, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await ReportAsync(
                "pipeline.overlayClearFailed", source, exception, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async ValueTask<int> DismissOnDemandAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var held = new List<(RuntimeTranslationTarget Target, ProfileRegion Region,
            OverlayStateCoordinator Coordinator, SourceGenerationToken Source)>();
        lock (_gate)
        {
            foreach ((ExecutionKey key, OcrResultSnapshot snapshot) in _visibleOcr)
            {
                SourceGenerationToken source = snapshot.ExecutionToken.Source;
                if (!_targets.TryGetValue(key.TargetInstanceId, out RuntimeTranslationTarget? target) ||
                    !_overlays.TryGetValue(key.TargetInstanceId, out OverlayStateCoordinator? coordinator))
                    continue;
                ProfileRegion? region = ResolveRegion(target.ProfileTarget, source.Area);
                if (region?.TriggerMode == RegionTriggerMode.OnHotkey)
                    held.Add((target, region, coordinator, source));
            }
        }
        // A manual result bypasses the text gate's unchanged-text check, so the next trigger
        // republishes even an unchanged screen without resetting the gate here.
        foreach (var item in held)
        {
            await ClearOverlayAsync(item.Target, item.Region, item.Coordinator, item.Source,
                cancellationToken).ConfigureAwait(false);
        }
        return held.Count;
    }

    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] active;
            lock (_gate) active = _workers.Select(item => item.Completion).ToArray();
            if (active.Length == 0) break;
            await Task.WhenAll(active).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (UnreportedObserverFailures() is { Length: > 0 } unreported)
            throw new AggregateException(unreported);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        ActiveExecution[] active;
        lock (_gate)
        {
            active = _workers.ToArray();
            foreach (ActiveExecution execution in active) execution.Cancellation.Cancel();
        }
        var failures = new List<Exception>();
        try
        {
            await Task.WhenAll(active.Select(item => item.Completion)).ConfigureAwait(false);
        }
        catch
        {
            foreach (Exception exception in active
                         .Select(item => item.Task.Exception)
                         .Where(exception => exception is not null)
                         .SelectMany(exception => exception!.Flatten().InnerExceptions))
            {
                if (!failures.Contains(exception, ReferenceEqualityComparer.Instance))
                    failures.Add(exception);
            }
        }
        finally
        {
            _shutdown.Dispose();
            _overlayWrites.Dispose();
        }
        failures.AddRange(UnreportedObserverFailures());
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task RunAsync(
        ExecutionKey key,
        ActiveExecution execution,
        RuntimeTranslationTarget target,
        ProfileRegion region,
        OverlayStateCoordinator coordinator,
        TextGeneration generation,
        IReadOnlyList<TranslationChannelDefinition> channels)
    {
        CancellationToken cancellationToken = execution.Cancellation.Token;
        execution.RetryAtUtc = null;
        IncrementalTranslationRegion? incremental = null;
        bool requested = false;
        RuntimeTranslationProgress? lastProgress = null;
        var outputs = new List<TranslationOutput>();
        try
        {
            lock (_gate)
            {
                if (!IsCurrentExecution(key, execution, target.ProfileRevision)) return;
                _incremental.TryGetValue(key, out incremental);
                if (incremental is not null)
                {
                    TextGeneration? missing = incremental.CreateRequest(incremental.Latest, channels, _timeProvider.GetUtcNow());
                    if (missing is null) return;
                    generation = missing;
                    requested = true;
                    PublishProgress(incremental, key.RegionId, true, channels);
                }
            }
            _activity?.Invoke("pipeline.translation.started");
            (OverlayPixelRect bounds, OverlayRegionStyleSnapshot style) =
                ProfileOverlaySnapshotFactory.Create(
                    region,
                    target.TargetPixelWidth,
                    target.TargetPixelHeight,
                    generation.SourceBounds,
                    target.ReducedMotion);
            Guid displayRegionId = generation.SourceToken.Area.Kind == CaptureAreaKind.UserRegion
                ? region.RegionId
                : generation.SourceToken.TextTrackId.Value;
            OverlayPixelRect[] sourceLines = [.. generation.Lines.Select(line =>
                ProfileOverlaySnapshotFactory.ToPixels(
                    line.Bounds, target.TargetPixelWidth, target.TargetPixelHeight))];
            if (incremental is null)
            {
                OverlayDesiredState initial = coordinator.BeginRegion(
                    displayRegionId, generation.SourceToken, bounds, style, sourceLines, channels);
                lastProgress = new(generation.SourceToken.RuntimeEpoch, generation.SourceToken.TargetInstanceId,
                    displayRegionId, TranslationFlowPhase.Translating, 0, generation.Lines.Count * channels.Count, null);
                _progress?.Invoke(lastProgress);
                if (!IsCurrentExecution(key, execution, target.ProfileRevision)) return;
                await ApplyOverlayAsync(initial, cancellationToken).ConfigureAwait(false);
            }
            bool mappingFailed = false;
            TranslationRunOptions runOptions = incremental is null ? _contextLedger.Apply(
                target.RunOptions, target.Profile.Context.RecentLineCount) : target.RunOptions with
                {
                    Context = target.RunOptions.Context with { Scene = null, Speaker = null, RecentSource = [], RecentTranslation = [] },
                };
            await foreach (TranslationOutput output in _orchestrator.RunAsync(
                               generation,
                               channels,
                               runOptions,
                               cancellationToken).ConfigureAwait(false))
            {
                if (!IsCurrentExecution(key, execution, target.ProfileRevision)) return;
                outputs.Add(output);
                if (output.RetryAtUtc is { } retryAt) execution.RetryAtUtc = retryAt;
                if (output.TerminalErrorCode is string providerError)
                    await ReportAsync(providerError, generation.SourceToken,
                        new InvalidOperationException("Translation provider returned an error."),
                        cancellationToken).ConfigureAwait(false);
                OverlayDesiredState? state = null;
                if (incremental is not null)
                {
                    bool valid;
                    lock (_gate)
                    {
                        if (!IsCurrentExecution(key, execution, target.ProfileRevision)) return;
                        valid = incremental.Accept(generation, output);
                        PublishProgress(incremental, displayRegionId, true, channels);
                        if (output.StreamCompleted || output.SourceLines is not null)
                            state = incremental.Present(coordinator, displayRegionId, CurrentTarget(target), region, channels);
                    }
                    if (!valid)
                    {
                        mappingFailed = true;
                        await ReportAsync("pipeline.translation.lineCountMismatch", generation.SourceToken,
                            new InvalidOperationException("Translation batch did not preserve source lines."),
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    TimeSpan refinementDelay = coordinator.GetRefinementDelay(output, region.Overlay.MinimumDwell);
                    if (refinementDelay > TimeSpan.Zero)
                        await Task.Delay(refinementDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
                    coordinator.TryApply(output, out state);
                    int completedChannels = outputs.Where(item => item.StreamCompleted && item.TerminalErrorCode is null)
                        .Select(item => item.ChannelId).Distinct().Count();
                    var progress = new RuntimeTranslationProgress(generation.SourceToken.RuntimeEpoch, generation.SourceToken.TargetInstanceId,
                        displayRegionId, output.RetryAtUtc is not null ? TranslationFlowPhase.CoolingDown :
                        output.TerminalErrorCode is not null ? TranslationFlowPhase.Failed :
                        completedChannels == channels.Count ? TranslationFlowPhase.Ready : TranslationFlowPhase.Translating,
                        completedChannels * generation.Lines.Count, generation.Lines.Count * channels.Count, output.RetryAtUtc);
                    if (progress != lastProgress) _progress?.Invoke(progress);
                    lastProgress = progress;
                }
                if (state is not null)
                {
                    if (!IsCurrentExecution(key, execution, target.ProfileRevision)) return;
                    await ApplyOverlayAsync(state, cancellationToken).ConfigureAwait(false);
                }
            }
            if (_records is not null)
                await _records.SaveAsync(
                    target.Profile.ProfileId,
                    generation,
                    region.Name,
                    outputs.AsReadOnly(),
                    cancellationToken).ConfigureAwait(false);
            string? latestTranslation = mappingFailed ? null : outputs
                .Where(output => output.StreamCompleted &&
                    output.TerminalErrorCode is null &&
                    output.Text.Length > 0)
                .OrderByDescending(output => output.StageIndex)
                .ThenByDescending(output => output.Attempt)
                .Select(output => output.Text)
                .FirstOrDefault();
            if (incremental is null)
                _contextLedger.Append(target.Profile.ProfileId, generation.SourceText, latestTranslation);
            if (latestTranslation is not null)
            {
                _recent.Add(target.Profile.ProfileId, new RecentTranslationEntry(
                    generation.SourceEventId.Value, generation.SourceText, [latestTranslation],
                    generation.CapturedAtUtc));
                if (Volatile.Read(ref _historyPanelVisible))
                {
                    try { await RepublishAsync(target.Profile.ProfileId, cancellationToken).ConfigureAwait(false); }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await ReportAsync("pipeline.overlayUpdateFailed", generation.SourceToken, exception,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                if (target.Profile.Speech.Enabled)
                {
                    var speech = new RuntimeSpeechRequest(latestTranslation, target.Profile.Speech.VoiceId);
                    Volatile.Write(ref _lastSpeech, speech);
                    await SpeakAsync(speech, cancellationToken).ConfigureAwait(false);
                }
                _activity?.Invoke("pipeline.translation.completed");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!_shutdown.IsCancellationRequested)
                _activity?.Invoke("pipeline.translation.cancelled");
        }
        catch (Exception exception)
        {
            await ReportAsync(
                "pipeline.translationFailed",
                generation.SourceToken,
                exception,
                _shutdown.Token).ConfigureAwait(false);
        }
        finally
        {
            OverlayDesiredState? final = null;
            lock (_gate)
            {
                if (requested && incremental is not null && !cancellationToken.IsCancellationRequested &&
                    IsCurrentExecution(key, execution, target.ProfileRevision))
                {
                    incremental.Complete(generation, channels, outputs, _timeProvider.GetUtcNow());
                    PublishProgress(incremental, key.RegionId, false, channels);
                    final = incremental.Present(coordinator, key.RegionId, CurrentTarget(target), region, channels);
                }
            }
            if (final is not null)
                try { await ApplyOverlayAsync(final, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception exception)
                {
                    await ReportOverlayFailureAsync(generation.SourceToken, exception, _shutdown.Token)
                        .ConfigureAwait(false);
                }
        }
    }

    private async Task RunDeferredAsync(
        ExecutionKey key,
        ActiveExecution execution,
        RuntimeTranslationTarget target,
        ProfileRegion region,
        OverlayStateCoordinator coordinator,
        TextGeneration generation,
        IReadOnlyList<TranslationChannelDefinition> channels)
    {
        await Task.Yield();
        while (true)
        {
            await RunAsync(key, execution, target, region, coordinator, generation, channels)
                .ConfigureAwait(false);
            TimeSpan delay = TimeSpan.Zero;
            lock (_gate)
            {
                if (!IsCurrentExecution(key, execution, target.ProfileRevision)) return;
                if (_incremental.TryGetValue(key, out var content))
                {
                    DateTimeOffset? next = content.NextWorkAt(channels, _timeProvider.GetUtcNow());
                    if (next is null) { _executions.Remove(key); return; }
                    execution.Generation = generation = content.Latest;
                    delay = next.Value - _timeProvider.GetUtcNow();
                    execution.Pending = null;
                }
                else if (execution.Pending is TextGeneration pending)
                {
                    execution.Pending = null;
                    execution.Generation = generation = pending;
                }
                else if (execution.RetryAtUtc is { } retryAt)
                {
                    delay = retryAt - _timeProvider.GetUtcNow();
                }
                else
                {
                    // Retire under the same lock used by enqueue, so a last-moment OCR
                    // observation cannot be stranded on a worker that has already exited.
                    _executions.Remove(key);
                    return;
                }
            }
            if (delay > TimeSpan.Zero)
                try { await Task.Delay(delay, _timeProvider, execution.Cancellation.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (execution.Cancellation.IsCancellationRequested) { return; }
        }
    }

    private void PublishProgress(IncrementalTranslationRegion content, Guid regionId, bool processing,
        IReadOnlyList<TranslationChannelDefinition> channels)
    {
        if (content.Progress(regionId, processing, _timeProvider.GetUtcNow(), channels) is { } progress)
            _progress?.Invoke(progress);
    }

    // A translation keeps the target it started with; only its pixel size may have moved on since.
    private RuntimeTranslationTarget CurrentTarget(RuntimeTranslationTarget started)
    {
        lock (_gate)
            return _targets.GetValueOrDefault(started.TargetInstanceId.Value) is { } current &&
                current.ProfileRevision == started.ProfileRevision ? current : started;
    }

    private bool IsCurrentExecution(
        ExecutionKey key,
        ActiveExecution execution,
        long profileRevision)
    {
        lock (_gate)
        {
            return _executions.TryGetValue(key, out ActiveExecution? current) &&
                ReferenceEquals(current, execution) &&
                !execution.Cancellation.IsCancellationRequested &&
                _targets.TryGetValue(key.TargetInstanceId, out RuntimeTranslationTarget? target) &&
                target.ProfileRevision == profileRevision;
        }
    }

    private async ValueTask ApplyOverlayAsync(OverlayDesiredState state, CancellationToken cancellationToken)
    {
        // Serialize IPC writes and discard superseded snapshots: an OCR observation and a
        // provider response may finish together, but must never publish revisions backwards.
        await _overlayWrites.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (!_overlays.TryGetValue(state.TargetInstanceId.Value, out var coordinator) ||
                    coordinator.Snapshot().OverlayRevision != state.OverlayRevision) return;
                if (_historyPanelVisible &&
                    _targets.TryGetValue(state.TargetInstanceId.Value, out RuntimeTranslationTarget? target) &&
                    OverlayHistoryPanel.Create(
                        _recent.Snapshot(target.Profile.ProfileId),
                        target.Profile.History.PanelEntryCount,
                        target.TargetPixelWidth,
                        target.TargetPixelHeight) is { } panel)
                {
                    state = new OverlayDesiredState(state.RuntimeEpoch, state.TargetInstanceId,
                        state.OverlayRevision, [.. state.Regions, panel]);
                }
            }
            await _overlay.ApplyAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally { _overlayWrites.Release(); }
    }

    public IReadOnlyList<string> RecentSourceText(Guid profileId) =>
        _recent.Snapshot(profileId).Select(entry => entry.SourceText).ToArray();

    public async ValueTask<bool> ReplaySpeechAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        RuntimeSpeechRequest? last = Volatile.Read(ref _lastSpeech);
        return last is not null && await SpeakAsync(last, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> SpeakAsync(RuntimeSpeechRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (_speech is null) throw new InvalidOperationException("speech.unavailable");
            await _speech.SpeakAsync(request, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _speechFailure, null);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A host without the voice fails every line the same way: report each new reason once.
            if (Interlocked.Exchange(ref _speechFailure, exception.Message) != exception.Message)
                await _failure(new RuntimePipelineFailure("pipeline.speechFailed", null, null, exception),
                    cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    public async ValueTask<bool> ToggleHistoryPanelAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool visible;
        lock (_gate) visible = _historyPanelVisible = !_historyPanelVisible;
        await RepublishAsync(profileId: null, cancellationToken).ConfigureAwait(false);
        return visible;
    }

    /// <summary>
    /// Resends the current overlay of every matching target so the history panel follows a toggle
    /// or a new entry. A target that has not drawn anything yet gets the panel with its first state.
    /// </summary>
    private async ValueTask RepublishAsync(Guid? profileId, CancellationToken cancellationToken)
    {
        OverlayDesiredState[] states;
        lock (_gate)
        {
            states = _overlays
                .Where(item => profileId is null ||
                    _targets.TryGetValue(item.Key, out RuntimeTranslationTarget? target) &&
                    target.Profile.ProfileId == profileId)
                .Select(item => item.Value.SnapshotOrNull())
                .OfType<OverlayDesiredState>()
                .ToArray();
        }
        foreach (OverlayDesiredState state in states)
            await ApplyOverlayAsync(state, cancellationToken).ConfigureAwait(false);
    }

    private static OcrResultSnapshot RebindProfileRevision(
        OcrResultSnapshot snapshot,
        long profileRevision)
    {
        SourceGenerationToken source = snapshot.ExecutionToken.Source;
        var reboundSource = new SourceGenerationToken(
            source.RuntimeEpoch,
            source.TargetInstanceId,
            source.Area,
            source.TextTrackId,
            source.SourceGeneration,
            profileRevision);
        var reboundExecution = new OcrExecutionToken(
            reboundSource,
            snapshot.ExecutionToken.OcrRunId,
            snapshot.ExecutionToken.Attempt,
            snapshot.ExecutionToken.ResultSequence,
            snapshot.ExecutionToken.IsManual);
        return snapshot with { ExecutionToken = reboundExecution };
    }

    private async Task ObserveCompletionAsync(ExecutionKey key, ActiveExecution execution)
    {
        try { await execution.Task.ConfigureAwait(false); }
        catch (Exception exception)
        {
            // RunAsync reports its own failures; it throws only when that report failed.
            CountObserverFailure(key.TargetInstanceId, "pipeline.translationFailed", exception);
        }
        finally
        {
            lock (_gate)
            {
                if (_executions.TryGetValue(key, out ActiveExecution? current) &&
                    ReferenceEquals(current, execution))
                    _executions.Remove(key);
                _workers.Remove(execution);
            }
            execution.Cancellation.Dispose();
        }
    }

    private sealed class ObserverFailure
    {
        public int Count { get; set; } = 1;
        public Exception? Unreported { get; set; }
    }

    /// <summary>
    /// Reports an overlay write that failed outside a translation attempt the first time it happens
    /// for its target; repeats are only counted, so a host that keeps rejecting snapshots costs one
    /// report and one entry. A failure that could not be reported is kept for
    /// <see cref="DrainAsync"/> and disposal.
    /// </summary>
    private async ValueTask ReportOverlayFailureAsync(
        SourceGenerationToken source,
        Exception exception,
        CancellationToken cancellationToken)
    {
        const string errorCode = "pipeline.overlayUpdateFailed";
        if (!CountObserverFailure(source.TargetInstanceId.Value, errorCode, unreported: null)) return;
        try
        {
            await ReportAsync(errorCode, source, exception, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception reportingFailure)
        {
            lock (_observerFailures)
                _observerFailures[(source.TargetInstanceId.Value, errorCode)].Unreported =
                    new AggregateException(exception, reportingFailure);
        }
    }

    /// <summary>
    /// Counts a failure under its target and code, keeping one entry per pair however often it
    /// repeats; true for the first occurrence.
    /// </summary>
    private bool CountObserverFailure(Guid target, string errorCode, Exception? unreported)
    {
        lock (_observerFailures)
        {
            if (_observerFailures.TryGetValue((target, errorCode), out ObserverFailure? seen))
            {
                seen.Count++;
                return false;
            }
            _observerFailures.Add((target, errorCode), new ObserverFailure { Unreported = unreported });
            return true;
        }
    }

    private Exception[] UnreportedObserverFailures()
    {
        lock (_observerFailures)
        {
            return [.. _observerFailures
                .Where(item => item.Value.Unreported is not null)
                .Select(item => new AggregateException(
                    $"{item.Key.Code} on target {item.Key.Target} could not be reported " +
                        $"({item.Value.Count} occurrences).",
                    item.Value.Unreported!))];
        }
    }

    private ValueTask ReportAsync(
        string errorCode,
        SourceGenerationToken source,
        Exception exception,
        CancellationToken cancellationToken) =>
        _failure(new RuntimePipelineFailure(
            errorCode,
            source.TargetInstanceId,
            source.TextTrackId,
            exception), cancellationToken);

    private static ProfileRegion? ResolveRegion(
        ProfileTarget target,
        CaptureAreaKey area)
    {
        IEnumerable<ProfileRegion> candidates = target.Regions;
        if (target.RemainingAreaRegion is not null)
            candidates = candidates.Append(target.RemainingAreaRegion);
        ProfileRegion[] matches = candidates.Where(region =>
            region.AreaMode == area.Kind &&
            (area.Kind != CaptureAreaKind.UserRegion ||
                region.RegionId == area.UserRegionId?.Value)).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("Multiple profile regions match one OCR area.");
        return matches.SingleOrDefault();
    }

    private static double OverlapFraction(NormalizedRect candidate, NormalizedRect exclusion)
    {
        double left = Math.Max(candidate.X, exclusion.X);
        double top = Math.Max(candidate.Y, exclusion.Y);
        double right = Math.Min(candidate.X + candidate.Width, exclusion.X + exclusion.Width);
        double bottom = Math.Min(candidate.Y + candidate.Height, exclusion.Y + exclusion.Height);
        if (right <= left || bottom <= top) return 0;
        return (right - left) * (bottom - top) /
            (candidate.Width * candidate.Height);
    }

}

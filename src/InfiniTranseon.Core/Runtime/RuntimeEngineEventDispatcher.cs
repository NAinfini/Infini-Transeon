using System.Collections.Concurrent;
using System.Diagnostics;
using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.Core.Runtime;

/// <summary>
/// OCR work that no longer applies: its crop outlived its deadline, or EngineHost rejected its
/// result because the profile, region or generation it belonged to has moved on. The work is
/// dropped where it happened; the event pump keeps running.
/// </summary>
public sealed class RuntimeOcrWorkDroppedException(string code)
    : Exception($"OCR work dropped: {code}.")
{
    public string Code { get; } = code;
}

public delegate ValueTask RuntimeCloudOcrEventHandler(
    RuntimeEngineEvent runtimeEvent,
    CancellationToken cancellationToken);

public delegate ValueTask RuntimeLocalOcrEventHandler(
    RuntimeEngineEvent runtimeEvent,
    CancellationToken cancellationToken);

public sealed class RuntimeEngineEventDispatcher
{
    private readonly RuntimeCloudOcrEventHandler _cloudOcr;
    private readonly Func<OcrResultSnapshot, CancellationToken, ValueTask> _ocrResult;
    private readonly Func<TargetLifecycleEvent, CancellationToken, ValueTask> _targetLifecycle;
    private readonly Func<RuntimeBudgetSnapshot, CancellationToken, ValueTask>? _budgetSnapshot;
    private readonly int _maximumConcurrentCloudOcr;
    private readonly RuntimeLocalOcrEventHandler? _localOcr;
    private readonly ConcurrentDictionary<string, byte> _droppedCodes = new(StringComparer.Ordinal);
    private readonly Action<string> _ocrWorkDropped;

    public RuntimeEngineEventDispatcher(
        RuntimeCloudOcrEventHandler cloudOcr,
        Func<OcrResultSnapshot, CancellationToken, ValueTask> ocrResult,
        Func<TargetLifecycleEvent, CancellationToken, ValueTask> targetLifecycle,
        Func<RuntimeBudgetSnapshot, CancellationToken, ValueTask>? budgetSnapshot = null,
        int maximumConcurrentCloudOcr = 4,
        RuntimeLocalOcrEventHandler? localOcr = null,
        Action<string>? ocrWorkDropped = null)
    {
        ArgumentNullException.ThrowIfNull(cloudOcr);
        ArgumentNullException.ThrowIfNull(ocrResult);
        ArgumentNullException.ThrowIfNull(targetLifecycle);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConcurrentCloudOcr, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            maximumConcurrentCloudOcr,
            RuntimeCapabilities.VersionOne.MaxOcrSessions);
        _cloudOcr = cloudOcr;
        _ocrResult = ocrResult;
        _targetLifecycle = targetLifecycle;
        _budgetSnapshot = budgetSnapshot;
        _maximumConcurrentCloudOcr = maximumConcurrentCloudOcr;
        _localOcr = localOcr;
        _ocrWorkDropped = ocrWorkDropped ?? (code => Trace.TraceWarning(
            $"InfiniTranseon OCR: work dropped ({code})."));
    }

    public async ValueTask DispatchAsync(
        RuntimeEngineEvent runtimeEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtimeEvent);
        ObjectDisposedException.ThrowIf(runtimeEvent.IsDisposed, runtimeEvent);
        cancellationToken.ThrowIfCancellationRequested();
        if (runtimeEvent.RuntimeEpoch == Guid.Empty)
            throw new RuntimeProtocolException(RuntimeProtocolError.InvalidRuntimeEpoch);
        if (runtimeEvent.DeadlineUtc <= DateTimeOffset.UtcNow)
        {
            if (IsOcrCrop(runtimeEvent.MessageKind))
                throw new RuntimeOcrWorkDroppedException("ocr.deadline.expired");
            throw new RuntimeProtocolException(RuntimeProtocolError.DeadlineExpired);
        }

        try
        {
            switch (runtimeEvent.MessageKind)
            {
                case RuntimeMessageKind.CloudOcrCropRequest:
                    await _cloudOcr(runtimeEvent, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                case RuntimeMessageKind.LocalOcrCropRequest:
                    if (_localOcr is null)
                        throw new RuntimeProtocolException(
                            RuntimeProtocolError.UnexpectedMessageKind);
                    await _localOcr(runtimeEvent, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                case RuntimeMessageKind.OcrResult:
                {
                    OcrResultSnapshot result = RuntimeOcrResultPayloadCodec.Decode(
                        runtimeEvent.Payload.Span);
                    if (result.ExecutionToken.Source.RuntimeEpoch != runtimeEvent.RuntimeEpoch)
                        throw new RuntimeProtocolException(RuntimeProtocolError.InvalidRuntimeEpoch);
                    await _ocrResult(result, cancellationToken).ConfigureAwait(false);
                    return;
                }
                case RuntimeMessageKind.TargetLifecycle:
                {
                    TargetLifecycleEvent lifecycle = RuntimeTargetLifecyclePayloadCodec.Decode(
                        runtimeEvent.Payload.Span);
                    await _targetLifecycle(lifecycle, cancellationToken).ConfigureAwait(false);
                    return;
                }
                case RuntimeMessageKind.RuntimeBudgetSnapshot:
                {
                    if (_budgetSnapshot is null)
                        throw new RuntimeProtocolException(
                            RuntimeProtocolError.UnexpectedMessageKind);
                    RuntimeBudgetSnapshot snapshot =
                        RuntimeBudgetSnapshotPayloadCodec.Decode(
                            runtimeEvent.Payload.Span);
                    if (snapshot.RuntimeEpoch != runtimeEvent.RuntimeEpoch)
                        throw new RuntimeProtocolException(
                            RuntimeProtocolError.InvalidRuntimeEpoch);
                    await _budgetSnapshot(snapshot, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                default:
                    throw new RuntimeProtocolException(RuntimeProtocolError.UnexpectedMessageKind);
            }
        }
        catch (InvalidDataException exception)
        {
            throw new RuntimeProtocolException(
                RuntimeProtocolError.InvalidPayloadLength, exception);
        }
    }

    /// <summary>
    /// Reads events without waiting for OCR capacity: lifecycle events, budget snapshots and OCR
    /// results are handled as they arrive, and crops beyond the concurrency limit wait in arrival
    /// order. EngineHost keeps at most one crop outstanding per region, which bounds that queue.
    /// </summary>
    public async Task PumpAsync(
        IAsyncEnumerable<RuntimeEngineEvent> events,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ocr = new HashSet<Task>();
        var waiting = new Queue<RuntimeEngineEvent>();
        IAsyncEnumerator<RuntimeEngineEvent> enumerator =
            events.GetAsyncEnumerator(stop.Token);
        Task<bool>? moveNext = null;
        RuntimeEngineEvent? current = null;
        try
        {
            moveNext = enumerator.MoveNextAsync().AsTask();
            while (true)
            {
                await ObserveCompletedCloudOcrAsync(ocr).ConfigureAwait(false);
                StartWaitingOcr(ocr, waiting, stop.Token);
                if (ocr.Count > 0)
                {
                    Task completed = await Task.WhenAny(
                        ocr.Append(moveNext)).ConfigureAwait(false);
                    if (!ReferenceEquals(completed, moveNext))
                    {
                        ocr.Remove(completed);
                        await completed.ConfigureAwait(false);
                        continue;
                    }
                }
                if (!await moveNext.ConfigureAwait(false))
                {
                    moveNext = null;
                    break;
                }

                current = enumerator.Current;
                if (IsOcrCrop(current.MessageKind))
                {
                    waiting.Enqueue(current);
                }
                else
                {
                    using (current)
                    {
                        await DispatchAsync(current, stop.Token).ConfigureAwait(false);
                    }
                }
                current = null;
                moveNext = enumerator.MoveNextAsync().AsTask();
            }
            while (waiting.Count > 0 || ocr.Count > 0)
            {
                StartWaitingOcr(ocr, waiting, stop.Token);
                await ObserveOneCloudOcrAsync(ocr).ConfigureAwait(false);
            }
        }
        catch
        {
            current?.Dispose();
            while (waiting.TryDequeue(out RuntimeEngineEvent? queued)) queued.Dispose();
            stop.Cancel();
            if (moveNext is not null)
            {
                try { await moveNext.ConfigureAwait(false); }
                catch { }
            }
            try { await Task.WhenAll(ocr).ConfigureAwait(false); }
            catch { }
            throw;
        }
        finally
        {
            stop.Cancel();
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsOcrCrop(RuntimeMessageKind kind) =>
        kind is RuntimeMessageKind.CloudOcrCropRequest or RuntimeMessageKind.LocalOcrCropRequest;

    private void StartWaitingOcr(
        HashSet<Task> ocr,
        Queue<RuntimeEngineEvent> waiting,
        CancellationToken cancellationToken)
    {
        while (ocr.Count < _maximumConcurrentCloudOcr &&
               waiting.TryDequeue(out RuntimeEngineEvent? next))
            ocr.Add(DispatchOwnedOcrAsync(next, cancellationToken));
    }

    private async Task DispatchOwnedOcrAsync(
        RuntimeEngineEvent runtimeEvent,
        CancellationToken cancellationToken)
    {
        using (runtimeEvent)
        {
            try
            {
                await DispatchAsync(runtimeEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (RuntimeOcrWorkDroppedException dropped)
            {
                // Reported once per code for the dispatcher's run; later drops with that code are
                // not reported again.
                if (_droppedCodes.TryAdd(dropped.Code, 0)) _ocrWorkDropped(dropped.Code);
            }
        }
    }

    private static async Task ObserveCompletedCloudOcrAsync(HashSet<Task> tasks)
    {
        foreach (Task completed in tasks.Where(task => task.IsCompleted).ToArray())
        {
            tasks.Remove(completed);
            await completed.ConfigureAwait(false);
        }
    }

    private static async Task ObserveOneCloudOcrAsync(HashSet<Task> tasks)
    {
        Task completed = await Task.WhenAny(tasks).ConfigureAwait(false);
        tasks.Remove(completed);
        await completed.ConfigureAwait(false);
    }
}

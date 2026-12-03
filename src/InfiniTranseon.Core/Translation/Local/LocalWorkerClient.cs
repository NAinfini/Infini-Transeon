using InfiniTranseon.Contracts.Translation;

namespace InfiniTranseon.Core.Translation.Local;

public interface ILocalTranslationClient : IAsyncDisposable
{
    ValueTask<LocalTranslationResponse> TranslateAsync(
        string modelId,
        string sourceLanguage,
        string targetLanguage,
        string text,
        int maximumOutputCharacters,
        CancellationToken cancellationToken);

    /// <summary>Reads the text in an RGB image with the worker's vision OCR model.</summary>
    ValueTask<LocalTranslationResponse> RecognizeAsync(
        int width,
        int height,
        byte[] rgb,
        int maximumOutputCharacters,
        CancellationToken cancellationToken);
}

public sealed class LocalWorkerClient : ILocalTranslationClient
{
    private readonly Stream _stream;
    private readonly Guid _sessionEpoch;
    private readonly SemaphoreSlim _singleRequest = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeStarted;
    private readonly TimeSpan _abandonedAnswerLimit;
    private volatile string? _fault;

    /// <param name="abandonedAnswerLimit">
    /// How long the answer to a request whose caller left may take before the session is taken as
    /// hung; <c>abandonedAnswerSeconds</c> in <c>local-worker.json</c> when not given.
    /// </param>
    public LocalWorkerClient(Stream authenticatedStream, Guid sessionEpoch, TimeSpan? abandonedAnswerLimit = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedStream);
        if (!authenticatedStream.CanRead || !authenticatedStream.CanWrite)
            throw new ArgumentException("Worker stream must be duplex.", nameof(authenticatedStream));
        if (sessionEpoch == Guid.Empty) throw new ArgumentException("Worker session epoch cannot be empty.", nameof(sessionEpoch));
        _stream = authenticatedStream;
        _sessionEpoch = sessionEpoch;
        _abandonedAnswerLimit = abandonedAnswerLimit ?? LocalWorkerTuning.Default.AbandonedAnswerLimit;
    }

    public async ValueTask<LocalTranslationResponse> TranslateAsync(
        string modelId,
        string sourceLanguage,
        string targetLanguage,
        string text,
        int maximumOutputCharacters,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > LocalWorkerProtocol.MaximumTextCharacters)
            throw new ArgumentOutOfRangeException(nameof(text));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumOutputCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumOutputCharacters, LocalWorkerProtocol.MaximumTextCharacters);
        return await SendAsync(
            new LocalTranslationRequest(
                LocalWorkerProtocol.Version,
                _sessionEpoch,
                Guid.NewGuid(),
                modelId,
                sourceLanguage,
                targetLanguage,
                text,
                maximumOutputCharacters),
            maximumOutputCharacters,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<LocalTranslationResponse> RecognizeAsync(
        int width,
        int height,
        byte[] rgb,
        int maximumOutputCharacters,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        ArgumentNullException.ThrowIfNull(rgb);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if ((long)width * height > LocalWorkerProtocol.MaximumImagePixels || rgb.Length != width * height * 3)
            throw new ArgumentOutOfRangeException(nameof(rgb));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumOutputCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumOutputCharacters, LocalWorkerProtocol.MaximumTextCharacters);
        return await SendAsync(
            new LocalRecognitionRequest(
                LocalWorkerProtocol.Version,
                _sessionEpoch,
                Guid.NewGuid(),
                width,
                height,
                rgb,
                maximumOutputCharacters),
            maximumOutputCharacters,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<LocalTranslationResponse> SendAsync(
        LocalWorkerRequest request,
        int maximumOutputCharacters,
        CancellationToken cancellationToken)
    {
        await _singleRequest.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
            if (_fault is { } fault) throw new IOException($"Local worker protocol session is no longer usable: {fault}");
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            _singleRequest.Release();
            throw;
        }
        // From here the exchange owns the request slot and the stream until its response frame has
        // been read whole, whatever the caller does: a frame cut between its header and its payload
        // leaves the stream at a position neither side can find again.
        Task<LocalTranslationResponse> exchange = ExchangeAsync(request);
        LocalTranslationResponse response;
        try
        {
            response = await exchange.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseding a caption is ordinary traffic, and the worker holds a multi-gigabyte model
            // that costs seconds to load: the request the caller abandoned is still being decoded and
            // its answer is read and thrown away, so the session stays usable.
            _ = AbandonAsync(exchange);
            throw;
        }
        if (response.ProtocolVersion != LocalWorkerProtocol.Version ||
            response.WorkerSessionEpoch != _sessionEpoch || response.RequestId != request.RequestId)
        {
            _fault = "the worker answered with a stale or mismatched identity";
            throw new InvalidDataException("Local worker returned stale or mismatched identity.");
        }
        if (response.Text?.Length > maximumOutputCharacters)
        {
            _fault = "the worker exceeded the output limit";
            throw new InvalidDataException("Local worker exceeded the output limit.");
        }
        return response;
    }

    /// <summary>Writes one request frame and reads its response frame, both whole, then frees the slot.</summary>
    private async Task<LocalTranslationResponse> ExchangeAsync(LocalWorkerRequest request)
    {
        try
        {
            await LocalWorkerFrameCodec.WriteAsync<LocalWorkerRequest>(_stream, request, _closing.Token)
                .ConfigureAwait(false);
            return await LocalWorkerFrameCodec.ReadAsync<LocalTranslationResponse>(_stream, _closing.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The stream is no longer at a frame boundary: the next request fails fast and the
            // session manager retires the worker instead of reading a misaligned frame.
            _fault ??= $"a request frame was cut off ({exception.GetType().Name})";
            throw;
        }
        finally
        {
            _singleRequest.Release();
        }
    }

    /// <summary>
    /// Waits for the answer to a request whose caller left. A worker that does not answer within the
    /// abandoned-answer limit holds the only request slot that OCR and translation share, so its
    /// exchange is ended and the session marked unusable: the next request fails, and the session
    /// manager retires the worker and starts a new one.
    /// </summary>
    private async Task AbandonAsync(Task<LocalTranslationResponse> exchange)
    {
        try
        {
            await exchange.WaitAsync(_abandonedAnswerLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _fault = $"the worker did not answer an abandoned request within {_abandonedAnswerLimit}";
            if (Volatile.Read(ref _disposeStarted) == 0)
            {
                try { await _closing.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
        }
        catch (Exception)
        {
            // Nobody waits for this answer any more; the exchange has already marked the session
            // unusable if the stream broke.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            await _disposeCompletion.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            // A resynchronizing read is waiting for a frame from a worker that disposal is about to
            // take away, and closing a pipe does not abort a read already in flight on it. Cancelling
            // that read is what lets the abandoned request release the slot disposal waits on, so
            // shutting the session down ends instead of outliving the worker it is retiring.
            await _closing.CancelAsync().ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
            await _singleRequest.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _singleRequest.Release();
            _closing.Dispose();
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
    }
}

/// <summary>The values in <c>local-worker.json</c>; see that file for units and meaning.</summary>
internal sealed record LocalWorkerTuning(TimeSpan AbandonedAnswerLimit, TimeSpan OnDemandIdleTimeout)
{
    private const string Resource = "InfiniTranseon.Core.Translation.Local.local-worker.json";

    internal static LocalWorkerTuning Default { get; } = Load();

    private static LocalWorkerTuning Load()
    {
        Dictionary<string, double> values = InfiniTranseon.Core.Ocr.OcrTuningData.Read(Resource);
        return new LocalWorkerTuning(
            TimeSpan.FromSeconds(values["abandonedAnswerSeconds"]),
            TimeSpan.FromSeconds(values["onDemandIdleSeconds"]));
    }
}

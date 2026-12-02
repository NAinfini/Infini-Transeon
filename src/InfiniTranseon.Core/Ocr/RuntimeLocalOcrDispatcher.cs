using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Runtime;

namespace InfiniTranseon.Core.Ocr;

public sealed class RuntimeLocalOcrDispatcher
{
    private readonly IOcrProbe? _probe;
    private readonly IRuntimeOcrResultSink _sink;
    private readonly VisionOcrFallback? _fallback;
    private readonly Action<SourceGenerationToken, DateTimeOffset>? _cropReceived;

    /// <param name="probe">The local PP-OCR reader; null when only vision-fallback crops arrive.</param>
    /// <param name="cropReceived">Told when each crop arrives, before it is read.</param>
    public RuntimeLocalOcrDispatcher(
        IOcrProbe? probe,
        IRuntimeOcrResultSink sink,
        VisionOcrFallback? fallback = null,
        Action<SourceGenerationToken, DateTimeOffset>? cropReceived = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (probe is null && fallback is null)
            throw new ArgumentException("A local OCR dispatcher needs a reader or a vision fallback.", nameof(probe));
        _probe = probe;
        _sink = sink;
        _fallback = fallback;
        _cropReceived = cropReceived;
    }

    public async ValueTask DispatchAsync(
        RuntimeEngineEvent runtimeEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtimeEvent);
        if (runtimeEvent.MessageKind != RuntimeMessageKind.LocalOcrCropRequest)
            throw new RuntimeProtocolException(RuntimeProtocolError.UnexpectedMessageKind);
        if (runtimeEvent.DeadlineUtc <= DateTimeOffset.UtcNow)
            throw new RuntimeProtocolException(RuntimeProtocolError.DeadlineExpired);

        LocalOcrCropRequest crop;
        try
        {
            crop = RuntimeLocalOcrCropRequestPayloadCodec.Decode(runtimeEvent.Payload.Span);
        }
        catch (InvalidDataException exception)
        {
            throw new RuntimeProtocolException(
                RuntimeProtocolError.InvalidPayloadLength,
                exception);
        }

        using (crop)
        {
            if (runtimeEvent.RuntimeEpoch != crop.ExecutionToken.Source.RuntimeEpoch)
                throw new RuntimeProtocolException(RuntimeProtocolError.InvalidRuntimeEpoch);
            if (crop.DeadlineUtc > runtimeEvent.DeadlineUtc)
                throw new RuntimeProtocolException(RuntimeProtocolError.InvalidDeadline);
            _cropReceived?.Invoke(crop.ExecutionToken.Source, DateTimeOffset.UtcNow);

            OcrResultSnapshot result;
            // Windows OCR regions send their crop here only when the native recognizer read
            // nothing; that crop goes to the vision fallback alone.
            bool windowsRead = _fallback?.ReadsEveryCrop(crop.ExecutionToken.Source) == true;
            if (windowsRead || _probe is null)
            {
                result = new OcrResultSnapshot(
                    crop.ExecutionToken,
                    [],
                    windowsRead ? "windows.media.ocr" : "paddleocr.onnx",
                    crop.RecognitionLanguage,
                    IsStable: windowsRead,
                    TerminalErrorCode: windowsRead ? null : "ocr.local.unavailable");
            }
            else try
            {
                OcrProbeResult reading = await _probe.RecognizeAsync(
                    new OcrProbeRequest(
                        crop.ExecutionToken.Source.Area.UserRegionId ??
                            new RegionId(crop.ExecutionToken.Source.TextTrackId.Value),
                        crop.PixelWidth,
                        crop.PixelHeight,
                        crop.EncodedCrop,
                        crop.RecognitionLanguage),
                    cancellationToken).ConfigureAwait(false);
                result = new OcrResultSnapshot(
                    crop.ExecutionToken,
                    reading.Lines,
                    "paddleocr.onnx",
                    reading.LanguageTag ?? crop.RecognitionLanguage,
                    IsStable: true,
                    TerminalErrorCode: null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (PaddleOcrUnavailableException exception)
            {
                result = new OcrResultSnapshot(
                    crop.ExecutionToken,
                    [],
                    "paddleocr.onnx",
                    crop.RecognitionLanguage,
                    IsStable: false,
                    exception.ErrorCode);
            }

            if (_fallback is not null)
                result = await _fallback.ApplyAsync(
                    result, crop.MimeType, crop.EncodedCrop, cancellationToken).ConfigureAwait(false);
            await _sink.SendAsync(result, cancellationToken).ConfigureAwait(false);
        }
    }
}

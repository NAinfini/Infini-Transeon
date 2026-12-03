using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using Microsoft.ML.OnnxRuntime;

namespace InfiniTranseon.Core.Ocr;

/// <summary>
/// Raised when a crop cannot be read with the local models. It carries a stable code so the caller
/// can tell "this language was never downloaded" apart from "the package on disk is broken", which
/// are the same sentence to a user but completely different problems to fix.
/// </summary>
public sealed class PaddleOcrUnavailableException(string errorCode, string message)
    : InvalidOperationException(message)
{
    public const string LanguageNotInstalledCode = "ocr.paddle.languageNotInstalled";
    public const string AutoLanguageUnsupportedCode = "ocr.paddle.autoLanguageUnsupported";
    public const string PackageInvalidCode = "ocr.paddle.packageInvalid";
    public const string ImageInvalidCode = "ocr.paddle.imageInvalid";
    public const string RuntimeUnavailableCode = "ocr.paddle.runtimeUnavailable";
    public const string ModelBusyCode = "ocr.paddle.modelBusy";

    /// <summary>Why the accurate tier reads with the CPU recognizer instead of the vision model.</summary>
    public const string VisionNoGpuCode = "ocr.vision.noGpu";
    public const string VisionNotHostedCode = "ocr.vision.notHosted";
    public const string VisionWorkerFailedCode = "ocr.vision.workerFailed";
    public const string VisionLoadingCode = "ocr.vision.loading";

    /// <summary>
    /// The worker answered, but not with text, for one block (output that is not text, over the
    /// output limit): that image is read with the CPU recognizer and the vision model stays in use.
    /// </summary>
    public const string VisionBlockFailedCode = "ocr.vision.blockFailed";

    public string ErrorCode { get; } = errorCode;
}

/// <summary>
/// Recognizes a caller-supplied crop with the downloaded PP-OCR models of the chosen tier. Sessions
/// are expensive to create and cheap to keep, so one engine per model pair is loaded on first use and
/// held until the probe is disposed.
///
/// The accurate tier reads through <c>vision</c>, the PaddleOCR-VL model in the model worker. When
/// that is not possible here at all (no vision reader, no usable GPU) it reads with the PP-OCRv6
/// recognizer from then on and reports the reason once through <c>visionFallback</c>. A worker
/// session that failed is not asked again; the next one, named by <c>visionSession</c>, is, and the
/// failure is reported once per session. A block the worker answered without text has its image
/// read with the CPU recognizer, reported once, and the vision model stays in use.
/// While <c>visionSession</c> names no session the worker is still starting, loading and warming up
/// its models, which takes tens of seconds, and each crop is read with the CPU recognizer instead
/// of waiting: a recognition the engine waits that long for backs up its event queue.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PaddleOcrProbe : IOcrProbe, IDisposable
{
    private sealed record LoadedEngine(PaddleOcrEngine Engine, IDisposable? ModelLease);

    private readonly IPaddleOcrModelCatalog _catalog;
    private readonly Func<string, PaddleOcrTier> _tier;
    private readonly Func<PaddleOcrModelSet, IDisposable>? _acquireModelLease;
    private readonly VisionBlockReader? _vision;
    private readonly Action<string>? _visionFallback;
    private readonly Dictionary<RegionId, LastReading> _lastReadings = [];
    private readonly Func<Guid?>? _visionSession;
    private readonly object _failedSessionLock = new();
    private Guid? _failedSession;
    private int _loadingReported;
    private int _blockFailureReported;
    private readonly Dictionary<string, LoadedEngine> _engines = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _visionUnavailable;
    private bool _disposed;

    public PaddleOcrProbe(
        IPaddleOcrModelCatalog catalog,
        Func<string, PaddleOcrTier> tier,
        Func<PaddleOcrModelSet, IDisposable>? acquireModelLease = null,
        VisionBlockReader? vision = null,
        Action<string>? visionFallback = null,
        Func<Guid?>? visionSession = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _tier = tier ?? throw new ArgumentNullException(nameof(tier));
        _acquireModelLease = acquireModelLease;
        _vision = vision;
        _visionFallback = visionFallback;
        _visionSession = visionSession;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (LoadedEngine loaded in _engines.Values)
        {
            try { loaded.Engine.Dispose(); }
            finally { loaded.ModelLease?.Dispose(); }
        }

        _engines.Clear();
        _gate.Dispose();
    }

    public async ValueTask<OcrProbeResult> RecognizeAsync(
        OcrProbeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.LanguageTag) ||
            string.Equals(request.LanguageTag, "auto", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaddleOcrUnavailableException(
                PaddleOcrUnavailableException.AutoLanguageUnsupportedCode,
                "The local OCR models are per-language and cannot detect the language themselves. " +
                "Choose the source language, or use the Windows recognizer, which follows the " +
                "account's display languages.");
        }

        PaddleOcrTier tier = _tier(request.LanguageTag);
        PaddleOcrEngine engine = await ResolveEngineAsync(request.LanguageTag, tier, cancellationToken)
            .ConfigureAwait(false);
        VisionBlockReader? vision = null;
        Guid session = Guid.Empty;
        if (tier == PaddleOcrTier.Accurate && Volatile.Read(ref _visionUnavailable) == 0)
        {
            vision = _vision;
            Guid? running = _visionSession?.Invoke();
            session = running ?? Guid.Empty;
            if (vision is null)
            {
                FallBackToRecognizer(PaddleOcrUnavailableException.VisionNotHostedCode);
            }
            else if (_visionSession is not null && running is null)
            {
                vision = null;
                if (Interlocked.Exchange(ref _loadingReported, 1) == 0)
                    _visionFallback?.Invoke(PaddleOcrUnavailableException.VisionLoadingCode);
            }
            else
            {
                lock (_failedSessionLock)
                    if (_failedSession == session) vision = null;
            }
        }
        bool blockFailed = false;

        long start = Stopwatch.GetTimestamp();
        // The text gate confirms a new text with a second observation of the same unchanged image.
        // Reading byte-identical pixels again with the same models gives the same lines by
        // construction, so the second observation reuses the first reading instead of spending
        // another detection and vision pass on it; the confirmation itself still takes place.
        byte[] crop = SHA256.HashData(request.EncodedCrop.Span);
        LastReading? last;
        lock (_lastReadings)
            _lastReadings.TryGetValue(request.RegionId, out last);
        PaddleOcrReading reading;
        if (last is not null && last.Matches(crop, request.LanguageTag!, tier, vision is not null))
        {
            reading = last.Reading;
        }
        else try
        {
            // Detection and the CPU recognizer take tens to hundreds of milliseconds; running them
            // inline would block whichever thread the caller awaited on, which for the wizard is the
            // UI thread.
            reading = await Task.Run(async () =>
            {
                try
                {
                    return await engine.ReadAsync(request.EncodedCrop, vision, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (PaddleOcrUnavailableException exception) when (vision is not null &&
                    exception.ErrorCode == PaddleOcrUnavailableException.RuntimeUnavailableCode)
                {
                    SkipFailedSession(session);
                    vision = null;
                    return await engine.ReadAsync(request.EncodedCrop, null, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (PaddleOcrUnavailableException exception) when (vision is not null &&
                    exception.ErrorCode == PaddleOcrUnavailableException.VisionBlockFailedCode)
                {
                    if (Interlocked.Exchange(ref _blockFailureReported, 1) == 0)
                        _visionFallback?.Invoke(PaddleOcrUnavailableException.VisionBlockFailedCode);
                    blockFailed = true;
                    vision = null;
                    return await engine.ReadAsync(request.EncodedCrop, null, cancellationToken)
                        .ConfigureAwait(false);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (TryMapReadFailure(exception, out string errorCode))
        {
            throw new PaddleOcrUnavailableException(errorCode, exception.Message);
        }
        if (vision is not null && !reading.ReadWithVision)
            FallBackToRecognizer(PaddleOcrUnavailableException.VisionNoGpuCode);
        // A block the vision model answered without text would get the same answer again: the CPU
        // reading of that image stands for the vision reading until the image changes.
        lock (_lastReadings)
            _lastReadings[request.RegionId] = new LastReading(
                crop, request.LanguageTag!, tier, blockFailed || vision is not null && reading.ReadWithVision, reading);
        TimeSpan latency = Stopwatch.GetElapsedTime(start);

        return new OcrProbeResult(
            reading.Text,
            [.. reading.Lines.Select(line => ToTextLine(line, request.PixelWidth, request.PixelHeight))],
            latency,
            ManagedPaddleOcrModelCatalog.NormalizeLanguageTag(request.LanguageTag));
    }

    /// <summary>
    /// The last reading of a region and what produced it: the crop's hash, the language, the tier
    /// and whether the vision model read it. Any difference means the image is read again.
    /// </summary>
    private sealed record LastReading(
        byte[] Crop,
        string LanguageTag,
        PaddleOcrTier Tier,
        bool Vision,
        PaddleOcrReading Reading)
    {
        public bool Matches(byte[] crop, string languageTag, PaddleOcrTier tier, bool vision) =>
            Crop.AsSpan().SequenceEqual(crop) && LanguageTag == languageTag && Tier == tier && Vision == vision;
    }

    /// <summary>
    /// Reads with the CPU recognizer while <paramref name="session"/> is the running worker session,
    /// and reports the failure once for it. The session manager retires a broken session and the
    /// next one has another identity, so the vision model is used again as soon as it runs.
    /// </summary>
    private void SkipFailedSession(Guid session)
    {
        lock (_failedSessionLock)
        {
            if (_failedSession == session) return;
            _failedSession = session;
        }
        _visionFallback?.Invoke(PaddleOcrUnavailableException.VisionWorkerFailedCode);
    }

    /// <summary>Switches the accurate tier to the CPU recognizer for good and reports why, once.</summary>
    private void FallBackToRecognizer(string reason)
    {
        if (Interlocked.Exchange(ref _visionUnavailable, 1) == 0)
            _visionFallback?.Invoke(reason);
    }

    private async ValueTask<PaddleOcrEngine> ResolveEngineAsync(
        string languageTag,
        PaddleOcrTier tier,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PaddleOcrModelSet? modelSet;
            try
            {
                if (!_catalog.TryResolve(languageTag, tier, out modelSet))
                {
                    throw new PaddleOcrUnavailableException(
                        PaddleOcrUnavailableException.LanguageNotInstalledCode,
                        $"No {tier} local OCR model is installed for '{languageTag}'.");
                }
            }
            catch (Exception exception) when (IsInvalidPackage(exception))
            {
                throw new PaddleOcrUnavailableException(
                    PaddleOcrUnavailableException.PackageInvalidCode,
                    exception.Message);
            }

            string key = modelSet.DetectionModelPath + "|" + modelSet.RecognitionModelPath;
            if (!_engines.TryGetValue(key, out LoadedEngine? loaded))
            {
                IDisposable? lease = null;
                try
                {
                    lease = _acquireModelLease?.Invoke(modelSet);
                    loaded = new LoadedEngine(PaddleOcrEngine.Load(modelSet), lease);
                    _engines[key] = loaded;
                }
                catch (PaddleOcrUnavailableException)
                {
                    lease?.Dispose();
                    throw;
                }
                catch (Exception exception) when (IsInvalidPackage(exception))
                {
                    lease?.Dispose();
                    throw new PaddleOcrUnavailableException(
                        PaddleOcrUnavailableException.PackageInvalidCode,
                        exception.Message);
                }
                catch (Exception exception) when (IsRuntimeUnavailable(exception))
                {
                    lease?.Dispose();
                    throw new PaddleOcrUnavailableException(
                        PaddleOcrUnavailableException.RuntimeUnavailableCode,
                        exception.Message);
                }
                catch
                {
                    lease?.Dispose();
                    throw;
                }
            }

            return loaded.Engine;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool TryMapReadFailure(Exception exception, out string errorCode)
    {
        if (exception is ArgumentException or ExternalException or NotSupportedException)
        {
            errorCode = PaddleOcrUnavailableException.ImageInvalidCode;
            return true;
        }
        if (exception is InvalidDataException)
        {
            errorCode = PaddleOcrUnavailableException.PackageInvalidCode;
            return true;
        }
        if (IsRuntimeUnavailable(exception))
        {
            errorCode = PaddleOcrUnavailableException.RuntimeUnavailableCode;
            return true;
        }

        errorCode = string.Empty;
        return false;
    }

    private static bool IsInvalidPackage(Exception exception) =>
        exception is InvalidDataException or IOException or UnauthorizedAccessException;

    private static bool IsRuntimeUnavailable(Exception exception) =>
        exception is OnnxRuntimeException or DllNotFoundException or BadImageFormatException or
            PlatformNotSupportedException or TypeInitializationException;

    /// <summary>
    /// Converts pixel bounds to the normalized rectangle the runtime contract uses. The crop the
    /// caller encoded and the pixel size it declared must agree; when they do not the bounds are
    /// clamped into range rather than throwing, because a slightly wrong rectangle is still a usable
    /// result and the text is what the caller asked for.
    /// </summary>
    private static TextLine ToTextLine(PaddleOcrLine line, int pixelWidth, int pixelHeight)
    {
        const double minimum = 1e-6;
        double imageWidth = Math.Max(pixelWidth, 1);
        double imageHeight = Math.Max(pixelHeight, 1);
        double x = Math.Clamp(line.X / imageWidth, 0, 1 - minimum);
        double y = Math.Clamp(line.Y / imageHeight, 0, 1 - minimum);
        double boxWidth = Math.Clamp(line.Width / imageWidth, minimum, 1 - x);
        double boxHeight = Math.Clamp(line.Height / imageHeight, minimum, 1 - y);

        return new TextLine(line.Text, new NormalizedRect(x, y, boxWidth, boxHeight), line.Confidence)
        {
            IsVertical = line.IsVertical,
        };
    }
}

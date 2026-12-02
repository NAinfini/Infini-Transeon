using System.Text.Json.Serialization;
using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.Contracts.Translation;

public static class LocalWorkerProtocol
{
    public const int Version = 2;

    /// <summary>
    /// The largest image a recognition request carries. A text block bigger than this is scaled down
    /// before it is sent; PaddleOCR-VL reads at most about a megapixel and scales anything larger down
    /// itself, so the bound costs no detail the model would have used.
    /// </summary>
    public const int MaximumImagePixels = 2_000_000;

    /// <summary>
    /// One frame carries at most one image of <see cref="MaximumImagePixels"/> RGB pixels, base64
    /// encoded (four characters per three bytes), plus its small JSON envelope.
    /// </summary>
    public const int MaximumFrameBytes = 4 * MaximumImagePixels + 64 * 1024;

    public const int MaximumTextCharacters = 16_384;
    public const long DefaultMaximumCommittedBytes = RuntimeCapabilities.ModelWorkerCommittedBytesLimit;
}

/// <summary>
/// What the worker hosts: a translation package, a vision OCR package, or both in one process, so
/// the two models share one GPU context. An empty directory means that model is not hosted.
/// </summary>
public sealed record LocalWorkerBootstrap(
    int ProtocolVersion,
    string PipeName,
    int ExpectedParentProcessId,
    Guid WorkerSessionEpoch,
    string BootstrapSecretBase64,
    string ManagedModelDirectory = "",
    string OcrModelDirectory = "");

/// <summary>
/// The worker's answer to the bootstrap: it proves it holds the secret the launcher just handed it,
/// over the pipe the launcher opened. Both sides read and write this same shape, so the field names
/// on the wire cannot drift apart.
/// </summary>
public sealed record LocalWorkerHandshake(
    int ProtocolVersion,
    Guid WorkerSessionEpoch,
    int WorkerProcessId,
    string Proof);

/// <summary>
/// Sent once after the handshake, when the worker has loaded and warmed up its models, or failed
/// to: where they run and why that device, how much GPU memory loading them took, and whether the
/// vision OCR model was loaded (it is only ever run on a GPU; on the CPU it would take seconds per
/// line, so the caller reads with its CPU recognizer instead). <see cref="ErrorCode"/> is set when
/// loading failed; the worker then exits. <see cref="KeepWarmMilliseconds"/> is the idle time after
/// which the worker keeps the GPU's clocks up, or zero when it does not (no model on a GPU).
/// </summary>
public sealed record LocalWorkerReady(
    int ProtocolVersion,
    Guid WorkerSessionEpoch,
    bool UsesGpu,
    string Device,
    long GpuMemoryUsedBytes,
    bool RecognizerLoaded,
    long WarmUpMilliseconds,
    string? ErrorCode,
    long KeepWarmMilliseconds = 0);

/// <summary>One request to the worker; the wire form names its kind.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(LocalTranslationRequest), "translate")]
[JsonDerivedType(typeof(LocalRecognitionRequest), "recognize")]
public abstract record LocalWorkerRequest(
    int ProtocolVersion,
    Guid WorkerSessionEpoch,
    Guid RequestId);

public sealed record LocalTranslationRequest(
    int ProtocolVersion,
    Guid WorkerSessionEpoch,
    Guid RequestId,
    string ModelId,
    string SourceLanguage,
    string TargetLanguage,
    string Text,
    int MaximumOutputCharacters) : LocalWorkerRequest(ProtocolVersion, WorkerSessionEpoch, RequestId);

/// <summary>
/// Reads the text in one image with the worker's vision OCR model. <see cref="Rgb"/> holds
/// <see cref="Width"/> x <see cref="Height"/> pixels, three bytes each, red first, rows top to
/// bottom. The answer is the text read, one line per line.
/// </summary>
public sealed record LocalRecognitionRequest(
    int ProtocolVersion,
    Guid WorkerSessionEpoch,
    Guid RequestId,
    int Width,
    int Height,
    byte[] Rgb,
    int MaximumOutputCharacters) : LocalWorkerRequest(ProtocolVersion, WorkerSessionEpoch, RequestId);

/// <summary>The worker's answer to either request.</summary>
public sealed record LocalTranslationResponse(
    int ProtocolVersion,
    Guid WorkerSessionEpoch,
    Guid RequestId,
    bool Success,
    string? Text,
    string? ErrorCode);

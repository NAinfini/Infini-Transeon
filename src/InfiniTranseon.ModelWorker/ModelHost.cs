using System.Diagnostics;
using System.Text.Json;
using InfiniTranseon.Contracts.Translation;

namespace InfiniTranseon.ModelWorker;

/// <summary>
/// The models one worker process hosts: a translator, a vision OCR model, or both. They load onto
/// the one device the native runtime chose, so OCR and translation share a GPU context instead of
/// each holding its own.
/// </summary>
internal sealed class ModelHost : IDisposable
{
    private const string WarmUpResource = "InfiniTranseon.ModelWorker.warmup.json";
    private const int WarmUpOutputCharacters = 64;
    private const byte WarmUpGrey = 128;

    private readonly LlamaModel? _keepWarmModel;
    private readonly int _keepWarmBurst;

    private ModelHost(ILocalModelRuntime? translator, LlamaPaddleOcrVlRuntime? recognizer, WarmUpData data)
    {
        Translator = translator;
        Recognizer = recognizer;
        // The translator's decodes are the cheapest that hold the clocks; the vision model, which only
        // ever loads onto a GPU, serves when the translator is not there or runs on the CPU.
        _keepWarmModel = translator is LlamaHyMtRuntime { UsesGpu: true } llama ? llama.Model : recognizer?.Model;
        int interval = (int)data.KeepWarm.Value("interval");
        if (_keepWarmModel is not null && interval > 0)
        {
            KeepWarmInterval = TimeSpan.FromMilliseconds(interval);
            KeepWarmIdleLimit = data.KeepWarm.Value("idleLimit") is var limit and > 0
                ? TimeSpan.FromSeconds(limit)
                : Timeout.InfiniteTimeSpan;
            _keepWarmBurst = Math.Max(1, (int)data.KeepWarm.Value("burst"));
        }
    }

    public ILocalModelRuntime? Translator { get; }

    public LlamaPaddleOcrVlRuntime? Recognizer { get; }

    /// <summary>
    /// How long the worker waits for a request before it runs a keep-warm burst; zero when keep-warm
    /// is off because no model runs on a GPU or the data turns it off.
    /// </summary>
    public TimeSpan KeepWarmInterval { get; }

    /// <summary>How long after the last request keep-warm bursts continue; infinite when they never pause.</summary>
    public TimeSpan KeepWarmIdleLimit { get; }

    /// <summary>
    /// Runs one keep-warm burst of one-token requests on the GPU model, stopping before the next one
    /// as soon as a real request is waiting, so that request waits for at most the one in flight.
    /// </summary>
    public void KeepWarm(Func<bool> requestWaiting)
    {
        for (int index = 0; index < _keepWarmBurst && !requestWaiting(); index++)
            _keepWarmModel!.KeepWarm();
    }

    /// <summary>
    /// Loads what the bootstrap names and runs the warm-up requests. The vision OCR model is loaded
    /// only onto a GPU: without one, or when it does not fit and lands on the CPU, it is left out and
    /// the ready frame says so, because the caller's CPU recognizer is many times faster there.
    /// </summary>
    public static (ModelHost Host, LocalWorkerReady Ready) Load(LocalWorkerBootstrap bootstrap)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        bool translatorWanted = !string.IsNullOrEmpty(bootstrap.ManagedModelDirectory);
        bool ocrWanted = !string.IsNullOrEmpty(bootstrap.OcrModelDirectory);
        bool native = ocrWanted ||
            (translatorWanted && LocalModelRuntimeFactory.UsesNativeRuntime(bootstrap.ManagedModelDirectory));
        (bool gpu, string device, ulong freeBefore) = native ? LlamaModel.Device() : (false, "CPU", 0UL);
        ILocalModelRuntime? translator = null;
        LlamaPaddleOcrVlRuntime? recognizer = null;
        try
        {
            if (translatorWanted)
                translator = LocalModelRuntimeFactory.Create(bootstrap.ManagedModelDirectory);
            if (ocrWanted && gpu)
            {
                recognizer = LocalModelRuntimeFactory.CreateRecognizer(bootstrap.OcrModelDirectory);
                if (!recognizer.UsesGpu)
                {
                    recognizer.Dispose();
                    recognizer = null;
                }
            }
            WarmUpData data = ReadWarmUpData();
            var host = new ModelHost(translator, recognizer, data);
            long warmUp = host.WarmUp(data);
            ulong freeAfter = freeBefore;
            if (native)
                (_, device, freeAfter) = LlamaModel.Device();
            // Everything that was asked for runs on the GPU; anything less is reported as the CPU.
            bool usesGpu = gpu &&
                (translator is not LlamaHyMtRuntime llama || llama.UsesGpu) &&
                (!ocrWanted || recognizer is not null);
            return (host, new LocalWorkerReady(
                LocalWorkerProtocol.Version,
                bootstrap.WorkerSessionEpoch,
                usesGpu,
                device,
                freeBefore > freeAfter ? (long)(freeBefore - freeAfter) : 0L,
                recognizer is not null,
                warmUp,
                null,
                (long)host.KeepWarmInterval.TotalMilliseconds));
        }
        catch
        {
            translator?.Dispose();
            recognizer?.Dispose();
            throw;
        }
    }

    /// <summary>Runs every warm-up request once and returns how long that took, in milliseconds.</summary>
    private long WarmUp(WarmUpData data)
    {
        long start = Stopwatch.GetTimestamp();
        if (Translator is LlamaHyMtRuntime translator)
        {
            foreach (WarmUpLine line in data.Translation.Lines)
                _ = translator.Translate(translator.ModelId,
                    data.Translation.SourceLanguage, data.Translation.TargetLanguage, line.Text, WarmUpOutputCharacters);
        }
        if (Recognizer is not null)
        {
            foreach (WarmUpImage image in data.Recognition.Images)
            {
                byte[] rgb = new byte[checked(image.Width * image.Height * 3)];
                Array.Fill(rgb, WarmUpGrey);
                _ = Recognizer.Recognize(image.Width, image.Height, rgb, WarmUpOutputCharacters);
            }
        }
        return (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    public void Dispose()
    {
        Translator?.Dispose();
        Recognizer?.Dispose();
    }

    private static WarmUpData ReadWarmUpData()
    {
        using Stream stream = typeof(ModelHost).Assembly.GetManifestResourceStream(WarmUpResource) ??
            throw new InvalidDataException("The worker's warm-up data is missing.");
        return JsonSerializer.Deserialize<WarmUpData>(
            stream, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ??
            throw new InvalidDataException("The worker's warm-up data is empty.");
    }

    private sealed record WarmUpData(WarmUpTranslation Translation, WarmUpRecognition Recognition, KeepWarmData KeepWarm);

    private sealed record KeepWarmData(KeepWarmValue[] Values)
    {
        public double Value(string id) => Values.SingleOrDefault(value => value.Id == id)?.Value ??
            throw new InvalidDataException($"The worker's keep-warm value '{id}' is missing.");
    }

    private sealed record KeepWarmValue(string Id, double Value);

    private sealed record WarmUpTranslation(string SourceLanguage, string TargetLanguage, WarmUpLine[] Lines);

    private sealed record WarmUpLine(string Id, string Text);

    private sealed record WarmUpRecognition(WarmUpImage[] Images);

    private sealed record WarmUpImage(string Id, int Width, int Height);
}

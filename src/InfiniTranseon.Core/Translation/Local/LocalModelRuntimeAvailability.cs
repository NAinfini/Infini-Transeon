using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace InfiniTranseon.Core.Translation.Local;

public static class LocalModelRuntimeAvailability
{
    public const string PhraseTableRuntime = "phrase-table-v1";
    public const string LlamaHyMtRuntime = "llama-cpp-hy-mt-v1";

    /// <summary>PaddleOCR-VL, run by the model worker on the native llama.cpp runtime.</summary>
    public const string LlamaPaddleOcrVlRuntime = "llama-cpp-paddleocr-vl-v1";
    public const string PpOcrOnnxRuntime = "ppocr-onnx-v6";
    public const string WorkerExecutableName = "InfiniTranseon.ModelWorker.exe";
    public const string NativeLibraryName = "InfiniTranseon.ModelRuntime.Native.dll";
    public const string OnnxRuntimeLibraryName = "onnxruntime.dll";
    private const uint NativeAbiVersion = 3;

    private static readonly ConcurrentDictionary<string, Lazy<bool>> NativeLibraryChecks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a package with this runtime reads text rather than translating it.</summary>
    public static bool IsOcr(string runtime) =>
        runtime is PpOcrOnnxRuntime or LlamaPaddleOcrVlRuntime;

    public static bool IsReady(ModelCatalogEntry model, string applicationDirectory)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string root = Path.GetFullPath(applicationDirectory);
        // OCR runs inside the application process on ONNX Runtime, so unlike translation it needs
        // neither the model worker nor the native translation library. Checking for the worker first
        // would report every OCR package unusable in a build that ships without it.
        if (string.Equals(model.Runtime, PpOcrOnnxRuntime, StringComparison.Ordinal))
            return File.Exists(Path.Combine(root, OnnxRuntimeLibraryName));
        if (!File.Exists(Path.Combine(root, WorkerExecutableName)))
            return false;
        return model.Runtime switch
        {
            PhraseTableRuntime => true,
            LlamaHyMtRuntime or LlamaPaddleOcrVlRuntime => HasCompatibleNativeLibrary(root),
            _ => false,
        };
    }

    /// <summary>
    /// Loads the native library once per process and reads its ABI version. The library stays
    /// loaded: ggml installs a process-wide terminate handler when it loads and asserts if it finds
    /// its own handler already installed, so unloading and loading it again aborted the process on
    /// the second check, and an unloaded library would leave that handler pointing at freed code.
    /// </summary>
    public static bool HasCompatibleNativeLibrary(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string path = Path.Combine(
            Path.GetFullPath(applicationDirectory),
            NativeLibraryName);
        if (!File.Exists(path))
            return false;
        return NativeLibraryChecks.GetOrAdd(path, key => new Lazy<bool>(() =>
        {
            if (!NativeLibrary.TryLoad(key, out IntPtr library))
                return false;
            if (!NativeLibrary.TryGetExport(
                    library,
                    "infini_model_runtime_abi_version",
                    out IntPtr symbol))
                return false;
            var version = Marshal.GetDelegateForFunctionPointer<AbiVersionDelegate>(symbol);
            return version() == NativeAbiVersion;
        })).Value;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersionDelegate();
}

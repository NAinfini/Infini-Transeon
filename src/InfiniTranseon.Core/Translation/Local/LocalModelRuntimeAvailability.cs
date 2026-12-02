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

    public static bool HasCompatibleNativeLibrary(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string path = Path.Combine(
            Path.GetFullPath(applicationDirectory),
            NativeLibraryName);
        if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out IntPtr library))
            return false;
        try
        {
            if (!NativeLibrary.TryGetExport(
                    library,
                    "infini_model_runtime_abi_version",
                    out IntPtr symbol))
                return false;
            var version = Marshal.GetDelegateForFunctionPointer<AbiVersionDelegate>(symbol);
            return version() == NativeAbiVersion;
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersionDelegate();
}

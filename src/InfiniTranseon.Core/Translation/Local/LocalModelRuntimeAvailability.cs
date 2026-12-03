using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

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
    private const uint NativeAbiVersion = 5;

    private static readonly ConcurrentDictionary<string, Lazy<IntPtr?>> NativeLibraries =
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

    /// <summary>Whether the native library beside the application has the ABI this build calls.</summary>
    public static bool HasCompatibleNativeLibrary(string applicationDirectory) =>
        NativeLibraryFor(applicationDirectory) is not null;

    /// <summary>
    /// The GPU a model worker should use, picked from DXGI before any Vulkan driver loads: the
    /// hardware adapter with the most dedicated video memory among those with a Vulkan driver. Null
    /// when the native library is missing or there is no such adapter.
    /// </summary>
    public static GpuAdapterChoice? PreferredGpu(string applicationDirectory)
    {
        if (NativeLibraryFor(applicationDirectory) is not { } library ||
            !NativeLibrary.TryGetExport(library, "infini_model_runtime_preferred_adapter", out IntPtr symbol))
            return null;
        var preferred = Marshal.GetDelegateForFunctionPointer<PreferredAdapterDelegate>(symbol);
        var adapter = new byte[512];
        var driver = new byte[260];
        var others = new byte[1024];
        if (preferred(adapter, (nuint)adapter.Length, driver, (nuint)driver.Length, others, (nuint)others.Length) != 1)
            return null;
        return new GpuAdapterChoice(Utf8(adapter), Utf8(driver), Utf8(others));
    }

    private static string Utf8(byte[] text) =>
        Encoding.UTF8.GetString(text, 0, Math.Max(0, Array.IndexOf(text, (byte)0)));

    /// <summary>
    /// Loads the native library once per process and checks its ABI version. The library stays
    /// loaded: ggml installs a process-wide terminate handler when it loads and asserts if it finds
    /// its own handler already installed, so unloading and loading it again aborted the process on
    /// the second check, and an unloaded library would leave that handler pointing at freed code.
    /// </summary>
    private static IntPtr? NativeLibraryFor(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string path = Path.Combine(
            Path.GetFullPath(applicationDirectory),
            NativeLibraryName);
        if (!File.Exists(path))
            return null;
        return NativeLibraries.GetOrAdd(path, key => new Lazy<IntPtr?>(() =>
        {
            if (!NativeLibrary.TryLoad(key, out IntPtr library) ||
                !NativeLibrary.TryGetExport(
                    library,
                    "infini_model_runtime_abi_version",
                    out IntPtr symbol))
                return null;
            var version = Marshal.GetDelegateForFunctionPointer<AbiVersionDelegate>(symbol);
            return version() == NativeAbiVersion ? library : null;
        })).Value;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PreferredAdapterDelegate(
        byte[] adapter,
        nuint adapterCapacity,
        byte[] driver,
        nuint driverCapacity,
        byte[] others,
        nuint othersCapacity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersionDelegate();
}

/// <summary>
/// The adapter a worker runs on, and Vulkan driver manifest file names: the one the worker's Vulkan
/// loader is limited to, and those of the other adapters (comma-separated) it therefore never loads.
/// </summary>
public sealed record GpuAdapterChoice(string Adapter, string VulkanDriver, string OtherVulkanDrivers);

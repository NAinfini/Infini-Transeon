using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace InfiniTranseon.ModelWorker;

/// <summary>
/// One GGUF model loaded by the native llama.cpp runtime. Every model in the worker loads onto the
/// one device the runtime chose for the process, so an OCR model and a translator share it.
/// </summary>
internal sealed partial class LlamaModel : IDisposable
{
    internal const string NativeLibraryName = "InfiniTranseon.ModelRuntime.Native";
    private const int ErrorBufferBytes = 256;
    private const int DeviceBufferBytes = 512;
    private const string KeepWarmPrompt = "ok";
    private const int KeepWarmOutputBytes = 64;
    private readonly NativeRuntimeHandle _runtime;

    private LlamaModel(NativeRuntimeHandle runtime, bool usesGpu)
    {
        _runtime = runtime;
        UsesGpu = usesGpu;
    }

    /// <summary>Whether the model ended up on a GPU rather than the CPU.</summary>
    public bool UsesGpu { get; }

    /// <summary>The chat template the GGUF file carries, or empty.</summary>
    public string ChatTemplate =>
        Marshal.PtrToStringUTF8(NativeMethods.ChatTemplate(_runtime)) ?? string.Empty;

    /// <summary>The text that stands for the image in a vision prompt.</summary>
    public static string MediaMarker => Marshal.PtrToStringUTF8(NativeMethods.MediaMarker()) ?? string.Empty;

    /// <summary>The device the runtime loads models onto, why, and its free memory now.</summary>
    public static (bool Gpu, string Description, ulong FreeBytes) Device()
    {
        byte[] description = new byte[DeviceBufferBytes];
        bool gpu = NativeMethods.Device(description, (nuint)description.Length, out ulong free, out _) != 0;
        return (gpu, ReadUtf8(description), free);
    }

    /// <param name="sequences">How many prompts <see cref="GenerateBatch"/> decodes side by side.</param>
    public static LlamaModel Load(string modelPath, string? projectorPath, int sequences = 1)
    {
        byte[] error = new byte[ErrorBufferBytes];
        int status = NativeMethods.Create(modelPath, projectorPath, -1, (uint)sequences, out NativeRuntimeHandle runtime,
            out int usesGpu, error, (nuint)error.Length);
        if (status != 0 || runtime.IsInvalid)
        {
            runtime?.Dispose();
            throw new InvalidDataException($"The local model could not be loaded: {ReadUtf8(error)}");
        }
        return new LlamaModel(runtime, usesGpu != 0);
    }

    /// <summary>Generates from a prompt, optionally with an RGB image; null text means status failed.</summary>
    public (int Status, string? Text) Generate(
        string prompt,
        int maximumOutputTokens,
        int outputCapacityBytes,
        (int Width, int Height, byte[] Rgb)? image = null)
    {
        byte[] output = new byte[outputCapacityBytes];
        byte[] error = new byte[ErrorBufferBytes];
        nuint outputBytes;
        int status = image is { } picture
            ? NativeMethods.GenerateWithImage(_runtime, prompt, (uint)picture.Width, (uint)picture.Height,
                picture.Rgb, (nuint)maximumOutputTokens, output, (nuint)output.Length, out outputBytes,
                error, (nuint)error.Length)
            : NativeMethods.Generate(_runtime, prompt, (nuint)maximumOutputTokens, output,
                (nuint)output.Length, out outputBytes, error, (nuint)error.Length);
        if (status != 0)
            return (status, null);
        return DecodeGenerated(output.AsSpan(0, checked((int)outputBytes))) is { } text ? (0, text) : (-1, null);
    }

    /// <summary>
    /// Generates from each prompt as <see cref="Generate"/> does, decoding them together; the texts
    /// come back in the prompts' order. Null texts mean status failed.
    /// </summary>
    public (int Status, string[]? Texts) GenerateBatch(
        IReadOnlyList<string> prompts,
        int maximumOutputTokens,
        int outputCapacityBytes)
    {
        var input = new List<byte>();
        foreach (string prompt in prompts)
        {
            input.AddRange(Encoding.UTF8.GetBytes(prompt));
            input.Add(0);
        }
        byte[] output = new byte[outputCapacityBytes];
        byte[] error = new byte[ErrorBufferBytes];
        int status = NativeMethods.GenerateBatch(_runtime, [.. input], (nuint)prompts.Count,
            (nuint)maximumOutputTokens, output, (nuint)output.Length, out nuint outputBytes, error, (nuint)error.Length);
        if (status != 0)
            return (status, null);
        // Each text ends in a zero byte, which UTF-8 never uses inside a character.
        var texts = new string[prompts.Count];
        int start = 0;
        for (int index = 0; index < texts.Length; index++)
        {
            int length = Array.IndexOf(output, (byte)0, start, checked((int)outputBytes) - start) - start;
            if (length < 0 || DecodeGenerated(output.AsSpan(start, length)) is not { } text)
                return (-1, null);
            texts[index] = text;
            start += length + 1;
        }
        return start == checked((int)outputBytes) ? (0, texts) : (-1, null);
    }

    /// <summary>
    /// The text of what the model generated. The runtime stops after a token budget, and the model's
    /// tokenizer spells a character it has no token for as one token per UTF-8 byte, so the budget
    /// can end in the middle of a character: that incomplete last character is dropped. Bytes that
    /// are not UTF-8 anywhere before the end are not text, and give null.
    /// </summary>
    internal static string? DecodeGenerated(ReadOnlySpan<byte> bytes)
    {
        char[] text = new char[bytes.Length];
        OperationStatus status = System.Text.Unicode.Utf8.ToUtf16(
            bytes, text, out _, out int written, replaceInvalidSequences: false, isFinalBlock: false);
        return status is OperationStatus.Done or OperationStatus.NeedMoreData ? new string(text, 0, written) : null;
    }

    /// <summary>
    /// One request of a one-token prompt and one generated token: two small decodes that keep the
    /// GPU busy for a moment. Its answer and status do not matter.
    /// </summary>
    public void KeepWarm() => _ = Generate(KeepWarmPrompt, 1, KeepWarmOutputBytes);

    public void Dispose() => _runtime.Dispose();

    /// <summary>A file inside the package directory, refusing links and anything outside it.</summary>
    internal static string ResolveDataFile(string root, string relativePath)
    {
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(prefix, relativePath));
        var file = new FileInfo(path);
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !file.Exists ||
            file.Length < 1 ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"The local model data file '{relativePath}' is invalid.");
        return path;
    }

    private static string ReadUtf8(byte[] buffer)
    {
        int length = Array.IndexOf(buffer, (byte)0);
        if (length < 0)
            length = buffer.Length;
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private sealed class NativeRuntimeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeRuntimeHandle() : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle()
        {
            NativeMethods.Destroy(handle);
            return true;
        }
    }

    private static partial class NativeMethods
    {
        [LibraryImport(NativeLibraryName, EntryPoint = "infini_llama_runtime_device")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial int Device(
            [Out] byte[] description,
            nuint descriptionCapacity,
            out ulong freeBytes,
            out ulong totalBytes);

        [LibraryImport(
            NativeLibraryName,
            EntryPoint = "infini_llama_runtime_create",
            StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial int Create(
            string modelPath,
            string? projectorPath,
            int gpuLayers,
            uint sequences,
            out NativeRuntimeHandle runtime,
            out int usesGpu,
            [Out] byte[] error,
            nuint errorCapacity);

        [LibraryImport(
            NativeLibraryName,
            EntryPoint = "infini_llama_runtime_generate",
            StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial int Generate(
            NativeRuntimeHandle runtime,
            string prompt,
            nuint maximumOutputTokens,
            [Out] byte[] output,
            nuint outputCapacity,
            out nuint outputBytes,
            [Out] byte[] error,
            nuint errorCapacity);

        [LibraryImport(NativeLibraryName, EntryPoint = "infini_llama_runtime_generate_batch")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial int GenerateBatch(
            NativeRuntimeHandle runtime,
            byte[] prompts,
            nuint promptCount,
            nuint maximumOutputTokens,
            [Out] byte[] output,
            nuint outputCapacity,
            out nuint outputBytes,
            [Out] byte[] error,
            nuint errorCapacity);

        [LibraryImport(
            NativeLibraryName,
            EntryPoint = "infini_llama_runtime_generate_with_image",
            StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial int GenerateWithImage(
            NativeRuntimeHandle runtime,
            string prompt,
            uint width,
            uint height,
            byte[] rgb,
            nuint maximumOutputTokens,
            [Out] byte[] output,
            nuint outputCapacity,
            out nuint outputBytes,
            [Out] byte[] error,
            nuint errorCapacity);

        [LibraryImport(NativeLibraryName, EntryPoint = "infini_llama_runtime_media_marker")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial IntPtr MediaMarker();

        [LibraryImport(NativeLibraryName, EntryPoint = "infini_llama_runtime_chat_template")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial IntPtr ChatTemplate(NativeRuntimeHandle runtime);

        [LibraryImport(NativeLibraryName, EntryPoint = "infini_llama_runtime_destroy")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial void Destroy(IntPtr runtime);
    }
}

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace InfiniTranseon.ModelWorker;

/// <summary>
/// Tencent Hy-MT2 translation models in GGUF form, run by llama.cpp. Each non-blank line of a
/// request is one prompt in the model card's default translation template, and its answer is one
/// line, so the reply lines up with the request line for line.
/// </summary>
public sealed partial class LlamaHyMtRuntime : ILocalModelRuntime
{
    public const string RuntimeId = "llama-cpp-hy-mt-v1";
    internal const string NativeLibraryName = "InfiniTranseon.ModelRuntime.Native";
    private const int ErrorBufferBytes = 256;
    private const int MaximumOutputTokensPerLine = 1024;
    private readonly string _modelId;
    private readonly NativeRuntimeHandle _runtime;
    private readonly string _turnPrefix;
    private readonly string _turnSuffix;

    // The model card asks for the Chinese prompt with Chinese language names whenever Chinese is on
    // either side of the pair, and the English prompt with English names otherwise.
    private static readonly IReadOnlyDictionary<string, (string Chinese, string English)> Languages =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["de"] = ("德语", "German"),
            ["en"] = ("英语", "English"),
            ["es"] = ("西班牙语", "Spanish"),
            ["fr"] = ("法语", "French"),
            ["it"] = ("意大利语", "Italian"),
            ["ja"] = ("日语", "Japanese"),
            ["ko"] = ("韩语", "Korean"),
            ["pl"] = ("波兰语", "Polish"),
            ["pt"] = ("葡萄牙语", "Portuguese"),
            ["ru"] = ("俄语", "Russian"),
            ["th"] = ("泰语", "Thai"),
            ["tr"] = ("土耳其语", "Turkish"),
            ["vi"] = ("越南语", "Vietnamese"),
            ["zh"] = ("中文", "Chinese"),
            ["zh-Hans"] = ("中文", "Chinese"),
            ["zh-Hant"] = ("繁体中文", "Traditional Chinese"),
        };

    public LlamaHyMtRuntime(string packageDirectory, string modelId, int gpuLayers = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        string root = Path.GetFullPath(packageDirectory);
        string[] models = Directory.GetFiles(root, "*.gguf", SearchOption.TopDirectoryOnly);
        if (models.Length != 1)
            throw new InvalidDataException("The local model package must hold exactly one GGUF file.");
        string model = ResolveDataFile(root, Path.GetFileName(models[0]));

        byte[] error = new byte[ErrorBufferBytes];
        int status = NativeMethods.Create(model, gpuLayers, out NativeRuntimeHandle runtime,
            out int usesGpu, error, (nuint)error.Length);
        if (status != 0 || runtime.IsInvalid)
        {
            runtime?.Dispose();
            throw new InvalidDataException(
                $"The local model could not be loaded: {ReadUtf8(error)}");
        }
        _modelId = modelId;
        _runtime = runtime;
        UsesGpu = usesGpu != 0;
        // Tencent's GGUF conversions do not share one chat format: the 1.8B file speaks the
        // Hunyuan-dense turn tokens, the 7B file the original Hy-MT2 ones. Each file's own template
        // says which, for a single user turn with no system prompt.
        string template = Marshal.PtrToStringUTF8(NativeMethods.ChatTemplate(_runtime)) ?? string.Empty;
        (_turnPrefix, _turnSuffix) = template.Contains("<｜hy_User｜>", StringComparison.Ordinal)
            ? ("<｜hy_begin▁of▁sentence｜><｜hy_User｜>", "<｜hy_Assistant｜>")
            : template.Contains("<|extra_0|>", StringComparison.Ordinal)
                ? ("<|startoftext|>", "<|extra_0|>")
                : throw new InvalidDataException("The local model's chat template is not a Hy-MT2 one.");
    }

    /// <summary>Whether the model ended up on a GPU rather than the CPU.</summary>
    public bool UsesGpu { get; }

    public PhraseTableTranslationResult Translate(
        string modelId,
        string sourceLanguage,
        string targetLanguage,
        string text,
        int maximumOutputCharacters)
    {
        if (!string.Equals(modelId, _modelId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(sourceLanguage) ||
            string.IsNullOrWhiteSpace(targetLanguage) ||
            string.IsNullOrWhiteSpace(text) ||
            maximumOutputCharacters is < 1 or > 16_384)
            return new(false, null, "local.invalidRequest");
        if (!Languages.TryGetValue(targetLanguage, out var target))
            return new(false, null, "local.languageUnsupported");
        bool chinese = target.English.EndsWith("Chinese", StringComparison.Ordinal) ||
            (Languages.TryGetValue(sourceLanguage, out var source) &&
                source.English.EndsWith("Chinese", StringComparison.Ordinal));

        string[] lines = text.Split('\n');
        var translated = new string[lines.Length];
        byte[] output = new byte[checked(maximumOutputCharacters * 4 + 1)];
        byte[] error = new byte[ErrorBufferBytes];
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                translated[index] = line;
                continue;
            }
            string instruction = chinese
                ? $"将以下文本翻译为{target.Chinese}，注意只需要输出翻译后的结果，不要额外解释：\n\n{line}"
                : $"Translate the following text into {target.English}. Note that you should only output the translated result without any additional explanation:\n\n{line}";
            string prompt = _turnPrefix + instruction + _turnSuffix;
            int status = NativeMethods.Generate(
                _runtime,
                prompt,
                (nuint)Math.Min(MaximumOutputTokensPerLine, maximumOutputCharacters),
                output,
                (nuint)output.Length,
                out nuint outputBytes,
                error,
                (nuint)error.Length);
            if (status != 0)
                return new(false, null, status == 4 ? "local.outputLimit" : "local.translationFailed");
            string result;
            try
            {
                result = new UTF8Encoding(false, true).GetString(output, 0, checked((int)outputBytes));
            }
            catch (DecoderFallbackException)
            {
                return new(false, null, "local.invalidResponse");
            }
            // One answer line per request line keeps the reply aligned with the region's lines.
            result = string.Join(' ', result.Split(['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (result.Length == 0)
                return new(false, null, "local.invalidResponse");
            translated[index] = result;
        }
        string joined = string.Join('\n', translated);
        return joined.Length <= maximumOutputCharacters
            ? new(true, joined, null)
            : new(false, null, "local.outputLimit");
    }

    public void Dispose() => _runtime.Dispose();

    private static string ResolveDataFile(string root, string relativePath)
    {
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(prefix, relativePath));
        var file = new FileInfo(path);
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !file.Exists ||
            file.Length < 1 ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(
                $"The local model data file '{relativePath}' is invalid.");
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
        [LibraryImport(
            NativeLibraryName,
            EntryPoint = "infini_llama_runtime_create",
            StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial int Create(
            string modelPath,
            int gpuLayers,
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

        [LibraryImport(
            NativeLibraryName,
            EntryPoint = "infini_llama_runtime_chat_template")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial IntPtr ChatTemplate(NativeRuntimeHandle runtime);

        [LibraryImport(
            NativeLibraryName,
            EntryPoint = "infini_llama_runtime_destroy")]
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        internal static partial void Destroy(IntPtr runtime);
    }
}

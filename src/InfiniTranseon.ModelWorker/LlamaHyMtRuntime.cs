namespace InfiniTranseon.ModelWorker;

/// <summary>
/// Tencent Hy-MT3 translation models in GGUF form, run by llama.cpp. Each non-blank line of a
/// request is one prompt in the model card's default translation template, and its answer is one
/// line, so the reply lines up with the request line for line. The prompts of one request are
/// decoded together, as many side by side as <c>decoding.json</c> allows.
/// </summary>
public sealed class LlamaHyMtRuntime : ILocalModelRuntime
{
    public const string RuntimeId = "llama-cpp-hy-mt-v1";
    private const int MaximumOutputTokensPerLine = 1024;
    private readonly string _modelId;
    private readonly LlamaModel _model;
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

    public LlamaHyMtRuntime(string packageDirectory, string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        string root = Path.GetFullPath(packageDirectory);
        string[] models = Directory.GetFiles(root, "*.gguf", SearchOption.TopDirectoryOnly);
        if (models.Length != 1)
            throw new InvalidDataException("The local model package must hold exactly one GGUF file.");
        string path = LlamaModel.ResolveDataFile(root, Path.GetFileName(models[0]));
        _modelId = modelId;
        _model = LlamaModel.Load(path, projectorPath: null, DecodingTuning.Default.TranslationSequences);
        // Tencent's GGUF conversions do not share one chat format: the 1.8B file speaks the
        // Hunyuan-dense turn tokens, the 7B file the older Hunyuan ones. Each file's own template
        // says which, for a single user turn with no system prompt.
        string template = _model.ChatTemplate;
        if (template.Contains("<｜hy_User｜>", StringComparison.Ordinal))
            (_turnPrefix, _turnSuffix) = ("<｜hy_begin▁of▁sentence｜><｜hy_User｜>", "<｜hy_Assistant｜>");
        else if (template.Contains("<|extra_0|>", StringComparison.Ordinal))
            (_turnPrefix, _turnSuffix) = ("<|startoftext|>", "<|extra_0|>");
        else
        {
            _model.Dispose();
            throw new InvalidDataException("The local model's chat template is not a Hy-MT one.");
        }
    }

    /// <summary>Whether the model ended up on a GPU rather than the CPU.</summary>
    public bool UsesGpu => _model.UsesGpu;

    public string ModelId => _modelId;

    internal LlamaModel Model => _model;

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
        var prompts = new List<string>(lines.Length);
        var prompted = new List<int>(lines.Length);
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
            prompts.Add(_turnPrefix + instruction + _turnSuffix);
            prompted.Add(index);
        }
        if (prompts.Count > 0)
        {
            (int status, string[]? results) = _model.GenerateBatch(
                prompts,
                Math.Min(MaximumOutputTokensPerLine, maximumOutputCharacters),
                checked(prompts.Count * (maximumOutputCharacters * 4 + 1)));
            if (results is null)
                return new(false, null, status switch
                {
                    4 => "local.outputLimit",
                    -1 => "local.invalidResponse",
                    _ => "local.translationFailed",
                });
            for (int item = 0; item < results.Length; item++)
            {
                // One answer line per request line keeps the reply aligned with the region's lines.
                string result = string.Join(' ', results[item].Split(['\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (result.Length == 0)
                    return new(false, null, "local.invalidResponse");
                translated[prompted[item]] = result;
            }
        }
        string joined = string.Join('\n', translated);
        return joined.Length <= maximumOutputCharacters
            ? new(true, joined, null)
            : new(false, null, "local.outputLimit");
    }

    public void Dispose() => _model.Dispose();
}

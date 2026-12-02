namespace InfiniTranseon.ModelWorker;

/// <summary>
/// PaddleOCR-VL in GGUF form (the language model plus its mmproj image projector), run by
/// llama.cpp's mtmd. One image is one prompt, "OCR:", decoded greedily, as measured; the answer is
/// the text read, one line per line.
/// </summary>
public sealed class LlamaPaddleOcrVlRuntime : IDisposable
{
    public const string RuntimeId = "llama-cpp-paddleocr-vl-v1";
    private const string ProjectorMarker = "mmproj";
    private const int MaximumOutputTokens = 1024;
    private readonly LlamaModel _model;
    private readonly string _prompt;

    public LlamaPaddleOcrVlRuntime(string packageDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        string root = Path.GetFullPath(packageDirectory);
        string[] files = Directory.GetFiles(root, "*.gguf", SearchOption.TopDirectoryOnly);
        string[] projectors = [.. files.Where(IsProjector)];
        string[] models = [.. files.Where(file => !IsProjector(file))];
        if (projectors.Length != 1 || models.Length != 1)
            throw new InvalidDataException(
                "The local OCR package must hold one GGUF model and one mmproj GGUF projector.");
        _model = LlamaModel.Load(
            LlamaModel.ResolveDataFile(root, Path.GetFileName(models[0])),
            LlamaModel.ResolveDataFile(root, Path.GetFileName(projectors[0])));
        // The model card's chat format for one user turn holding an image and the task text; mtmd
        // puts the <|IMAGE_START|> and <|IMAGE_END|> tokens around the marker itself.
        if (!_model.ChatTemplate.Contains("<|IMAGE_PLACEHOLDER|>", StringComparison.Ordinal))
        {
            _model.Dispose();
            throw new InvalidDataException("The local OCR model's chat template is not a PaddleOCR-VL one.");
        }
        _prompt = "<|begin_of_sentence|>User: " + LlamaModel.MediaMarker + "OCR:\nAssistant:\n";
    }

    /// <summary>Whether the model ended up on a GPU rather than the CPU.</summary>
    public bool UsesGpu => _model.UsesGpu;

    internal LlamaModel Model => _model;

    public PhraseTableTranslationResult Recognize(int width, int height, byte[] rgb, int maximumOutputCharacters)
    {
        if (width < 1 || height < 1 || rgb is null || rgb.Length != (long)width * height * 3 ||
            maximumOutputCharacters is < 1 or > 16_384)
            return new(false, null, "local.invalidRequest");
        (int status, string? text) = _model.Generate(
            _prompt,
            Math.Min(MaximumOutputTokens, maximumOutputCharacters),
            checked(maximumOutputCharacters * 4 + 1),
            (width, height, rgb));
        if (text is null)
            return new(false, null, status switch
            {
                4 => "local.outputLimit",
                -1 => "local.invalidResponse",
                _ => "local.recognitionFailed",
            });
        string lines = string.Join('\n', text.Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return lines.Length <= maximumOutputCharacters
            ? new(true, lines, null)
            : new(false, null, "local.outputLimit");
    }

    public void Dispose() => _model.Dispose();

    private static bool IsProjector(string path) =>
        Path.GetFileName(path).Contains(ProjectorMarker, StringComparison.OrdinalIgnoreCase);
}

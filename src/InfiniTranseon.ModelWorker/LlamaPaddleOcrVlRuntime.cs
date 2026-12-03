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
        string lines = string.Join('\n', VisionMarkup.ToPlainText(text).Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return lines.Length <= maximumOutputCharacters
            ? new(true, lines, null)
            : new(false, null, "local.outputLimit");
    }

    public void Dispose() => _model.Dispose();

    private static bool IsProjector(string path) =>
        Path.GetFileName(path).Contains(ProjectorMarker, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// PaddleOCR-VL's OCR task writes text it sees raised, lowered or underlined as inline LaTeX, even
/// on screens with no mathematics: a footnote mark comes back as <c>\(^{[a]}\)</c>, an underlined
/// title as <c>\(\underline{\text{Video game}}\)</c>, a <c>&gt;&gt;&gt;</c> prompt as <c>\(\gg\gg\)</c>.
/// "OCR:" is already the model card's plain OCR prompt, so the markup is turned into the text it
/// stands for here: inside <c>\( \)</c> and <c>\[ \]</c>, a command that names a symbol becomes that
/// symbol, every other command is dropped and its arguments kept, and braces, sub- and superscript
/// marks go. Text outside the delimiters is not touched.
/// </summary>
internal static class VisionMarkup
{
    private static readonly System.Text.RegularExpressions.Regex Span = new(
        @"\\\((.*?)\\\)|\\\[(.*?)\\\]", System.Text.RegularExpressions.RegexOptions.Singleline);
    private static readonly System.Text.RegularExpressions.Regex Command = new(@"\\([A-Za-z]+) ?|\\(.)");

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["gg"] = "≫", ["ll"] = "≪", ["times"] = "×", ["div"] = "÷", ["cdot"] = "·", ["pm"] = "±",
        ["mp"] = "∓", ["leq"] = "≤", ["le"] = "≤", ["geq"] = "≥", ["ge"] = "≥", ["neq"] = "≠", ["ne"] = "≠",
        ["approx"] = "≈", ["sim"] = "~", ["equiv"] = "≡", ["infty"] = "∞", ["to"] = "→", ["rightarrow"] = "→",
        ["leftarrow"] = "←", ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["leftrightarrow"] = "↔",
        ["uparrow"] = "↑", ["downarrow"] = "↓", ["circ"] = "°", ["degree"] = "°", ["ldots"] = "…",
        ["dots"] = "…", ["cdots"] = "⋯", ["prime"] = "′", ["bullet"] = "•", ["star"] = "⋆", ["ast"] = "*",
        ["in"] = "∈", ["cup"] = "∪", ["cap"] = "∩", ["partial"] = "∂", ["nabla"] = "∇", ["sum"] = "∑",
        ["prod"] = "∏", ["int"] = "∫", ["sqrt"] = "√", ["checkmark"] = "✓", ["square"] = "□",
        ["triangle"] = "△", ["copyright"] = "©", ["S"] = "§", ["P"] = "¶", ["mid"] = "|", ["vert"] = "|",
        ["lvert"] = "|", ["rvert"] = "|", ["langle"] = "⟨", ["rangle"] = "⟩", ["backslash"] = "\\",
        ["quad"] = " ", ["qquad"] = " ", ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ",
        ["epsilon"] = "ε", ["theta"] = "θ", ["lambda"] = "λ", ["mu"] = "μ", ["pi"] = "π", ["sigma"] = "σ",
        ["tau"] = "τ", ["phi"] = "φ", ["omega"] = "ω", ["Delta"] = "Δ", ["Sigma"] = "Σ", ["Omega"] = "Ω",
    };

    public static string ToPlainText(string text) =>
        text.Contains('\\') ? Span.Replace(text, match => Plain(match.Groups[match.Groups[1].Success ? 1 : 2].Value)) : text;

    private static string Plain(string math)
    {
        // Escaped braces survive the brace removal below as private-use stand-ins.
        string text = Command.Replace(math, match => match.Groups[1].Success
            ? Symbols.GetValueOrDefault(match.Groups[1].Value, string.Empty)
            : match.Groups[2].Value switch
            {
                "{" => "",
                "}" => "",
                "," or ";" or ":" or " " => " ",
                "!" => string.Empty,
                var other => other,
            });
        var plain = new System.Text.StringBuilder(text.Length);
        foreach (char character in text)
            if (character is not ('{' or '}' or '^' or '_'))
                plain.Append(character is '~' ? ' ' : character);
        return System.Text.RegularExpressions.Regex.Replace(plain.ToString(), " {2,}", " ").Trim()
            .Replace('', '{').Replace('', '}');
    }
}

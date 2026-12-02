using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace InfiniTranseon.Core.Ocr;

/// <summary>Differentiable-binarization post-processing, as the detector's export declares it.</summary>
internal sealed record DetectionSettings(float BinaryThreshold, double BoxScoreThreshold, double UnclipRatio);

/// <summary>Recognizer input height and the characters its output classes stand for, blank excluded.</summary>
internal sealed record RecognitionSettings(int InputHeight, IReadOnlyList<string> Characters);

/// <summary>
/// Reads the <c>inference.yml</c> PaddleOCR exports beside every ONNX model. Everything that
/// differs between PP-OCR generations — detection thresholds, recognition input height and the
/// character dictionary — comes from there, so one pipeline runs every generation the catalog ships.
/// </summary>
internal static class PaddleOcrConfiguration
{
    internal static DetectionSettings ReadDetection(string modelPath)
    {
        YamlMappingNode post = Section(Load(modelPath), "PostProcess");
        return new DetectionSettings(
            (float)Number(post, "thresh"),
            Number(post, "box_thresh"),
            Number(post, "unclip_ratio"));
    }

    internal static RecognitionSettings ReadRecognition(string modelPath)
    {
        YamlMappingNode root = Load(modelPath);
        YamlSequenceNode? shape = Section(root, "PreProcess")
            .Children.TryGetValue(new YamlScalarNode("transform_ops"), out YamlNode? ops) && ops is YamlSequenceNode steps
            ? steps.Children.OfType<YamlMappingNode>()
                .Select(step => step.Children.TryGetValue(new YamlScalarNode("RecResizeImg"), out YamlNode? resize)
                    ? resize as YamlMappingNode
                    : null)
                .OfType<YamlMappingNode>()
                .Select(resize => resize.Children.TryGetValue(new YamlScalarNode("image_shape"), out YamlNode? value)
                    ? value as YamlSequenceNode
                    : null)
                .FirstOrDefault(value => value is not null)
            : null;
        if (shape is not { Children.Count: 3 } ||
            !int.TryParse(((YamlScalarNode)shape.Children[1]).Value, CultureInfo.InvariantCulture, out int height) ||
            height < 8)
        {
            throw Invalid(modelPath, "RecResizeImg.image_shape");
        }

        if (!Section(root, "PostProcess").Children.TryGetValue(new YamlScalarNode("character_dict"), out YamlNode? dictionary) ||
            dictionary is not YamlSequenceNode { Children.Count: > 0 } characters)
        {
            throw Invalid(modelPath, "PostProcess.character_dict");
        }

        return new RecognitionSettings(
            height,
            [.. characters.Children.Select(node => ((YamlScalarNode)node).Value ?? string.Empty)]);
    }

    private static YamlMappingNode Load(string modelPath)
    {
        string path = Path.ChangeExtension(modelPath, ".yml");
        using var reader = new StreamReader(path);
        var stream = new YamlStream();
        try
        {
            stream.Load(reader);
        }
        catch (YamlDotNet.Core.YamlException exception)
        {
            throw new InvalidDataException($"The OCR configuration '{path}' is not valid YAML.", exception);
        }

        return stream.Documents.FirstOrDefault()?.RootNode as YamlMappingNode ??
            throw new InvalidDataException($"The OCR configuration '{path}' is empty.");
    }

    private static YamlMappingNode Section(YamlMappingNode root, string name) =>
        root.Children.TryGetValue(new YamlScalarNode(name), out YamlNode? node) && node is YamlMappingNode section
            ? section
            : throw new InvalidDataException($"The OCR configuration has no '{name}' section.");

    private static double Number(YamlMappingNode section, string key) =>
        section.Children.TryGetValue(new YamlScalarNode(key), out YamlNode? node) &&
        node is YamlScalarNode { Value: { } text } &&
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : throw new InvalidDataException($"The OCR configuration has no numeric '{key}'.");

    private static InvalidDataException Invalid(string modelPath, string key) =>
        new($"The OCR configuration beside '{modelPath}' has no usable '{key}'.");
}

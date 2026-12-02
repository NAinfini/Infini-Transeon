using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniTranseon.Core.Ocr;

internal readonly record struct RecognizedText(string Text, double Confidence);

/// <summary>
/// PP-OCR recognition: a CRNN whose CTC output is greedily decoded against the character dictionary
/// the package's <c>inference.yml</c> declares.
///
/// The output has one class per dictionary entry plus the CTC blank at index 0, so entry <c>i</c>
/// is class <c>i + 1</c>. A model exported with <c>use_space_char</c> has one class more, the space,
/// after the dictionary. Any other count means the dictionary does not belong to the model, and the
/// model is rejected at construction instead of silently decoding to gibberish.
/// </summary>
internal sealed class PaddleTextRecognizer : IDisposable
{
    private const int MinimumWidth = 16;

    /// <summary>The widest input the PP-OCR exports declare (their dynamic-shape maximum).</summary>
    private const int MaximumWidth = 3200;

    private readonly InferenceSession _recognizer;
    private readonly int _inputHeight;
    private readonly string[] _characters;

    internal PaddleTextRecognizer(InferenceSession recognizer, RecognitionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(settings);
        _recognizer = recognizer;
        _inputHeight = settings.InputHeight;

        int classes = recognizer.OutputMetadata.Values.First().Dimensions[^1];
        _characters = (classes - settings.Characters.Count) switch
        {
            1 => [.. settings.Characters],
            2 => [.. settings.Characters, " "],
            _ => throw new InvalidDataException(
                $"The recognition dictionary declares {settings.Characters.Count} characters but the " +
                $"model emits {classes} classes; one blank class (and optionally a space) was " +
                "expected. Refusing to decode against a mismatched character set."),
        };
    }

    public void Dispose() => _recognizer.Dispose();

    internal RecognizedText Recognize(RgbImage crop)
    {
        ArgumentNullException.ThrowIfNull(crop);
        int width = Math.Clamp(
            (int)Math.Ceiling(_inputHeight * (double)crop.Width / crop.Height),
            MinimumWidth,
            MaximumWidth);
        RgbImage resized = crop.Resize(width, _inputHeight);

        var input = new DenseTensor<float>([1, 3, _inputHeight, width]);
        Normalize(resized, input);
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _recognizer.Run(
            [NamedOnnxValue.CreateFromTensor(_recognizer.InputMetadata.Keys.First(), input)]);
        return Decode(outputs.First().AsTensor<float>());
    }

    /// <summary>
    /// Scales to [-1, 1] in BGR plane order, which is what the recognition head was trained on
    /// (PaddleOCR decodes with OpenCV).
    /// </summary>
    private static void Normalize(RgbImage image, DenseTensor<float> destination)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                int source = ((y * image.Width) + x) * 3;
                for (int channel = 0; channel < 3; channel++)
                {
                    destination[0, channel, y, x] =
                        ((image.Pixels[source + 2 - channel] / 255f) - 0.5f) / 0.5f;
                }
            }
        }
    }
    /// <summary>
    /// Greedy CTC: take the strongest class at each timestep, collapse runs of the same class, and
    /// drop the blank. Confidence is the mean probability of the timesteps that produced a character.
    /// </summary>
    private RecognizedText Decode(Tensor<float> logits)
    {
        int steps = logits.Dimensions[1];
        int classes = logits.Dimensions[2];
        var text = new System.Text.StringBuilder();
        double total = 0;
        int emitted = 0;
        int previous = -1;

        for (int step = 0; step < steps; step++)
        {
            int best = 0;
            float bestScore = logits[0, step, 0];
            for (int candidate = 1; candidate < classes; candidate++)
            {
                if (logits[0, step, candidate] > bestScore)
                {
                    bestScore = logits[0, step, candidate];
                    best = candidate;
                }
            }

            if (best != 0 && best != previous)
            {
                text.Append(_characters[best - 1]);
                total += bestScore;
                emitted++;
            }

            previous = best;
        }

        return new RecognizedText(text.ToString(), emitted == 0 ? 0 : total / emitted);
    }
}

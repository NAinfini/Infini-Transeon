using System.Runtime.Versioning;
using Microsoft.ML.OnnxRuntime;

namespace InfiniTranseon.Core.Ocr;

/// <summary>
/// One recognized run of text with its pixel bounds inside the image that was read.
/// </summary>
public sealed record PaddleOcrLine(
    string Text,
    double Confidence,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsVertical);

public sealed record PaddleOcrReading(string Text, IReadOnlyList<PaddleOcrLine> Lines);

/// <summary>
/// The complete PP-OCR pipeline for one language: detect text regions, then recognize each one.
/// The models' own configuration files carry everything that differs between PP-OCR generations.
/// Everything runs in-process on ONNX Runtime, so a machine
/// that has already downloaded the package keeps reading text with no network at all.
///
/// A column of vertical CJK text is detected as one tall region and rotated a quarter turn to be
/// read, as the reference implementation does; the PP-OCRv6 recognizer reads those sideways glyphs
/// (the mock game's vertical scene comes back character-exact), and columns are ordered right to left.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PaddleOcrEngine : IDisposable
{
    private readonly PaddleTextDetector _detector;
    private readonly PaddleTextRecognizer _recognizer;

    private PaddleOcrEngine(PaddleTextDetector detector, PaddleTextRecognizer recognizer)
    {
        _detector = detector;
        _recognizer = recognizer;
    }

    public static PaddleOcrEngine Load(PaddleOcrModelSet modelSet)
    {
        ArgumentNullException.ThrowIfNull(modelSet);
        DetectionSettings detectionSettings = PaddleOcrConfiguration.ReadDetection(modelSet.DetectionModelPath);
        RecognitionSettings recognitionSettings =
            PaddleOcrConfiguration.ReadRecognition(modelSet.RecognitionModelPath);
        InferenceSession? detection = null;
        InferenceSession? recognition = null;
        try
        {
            detection = new InferenceSession(modelSet.DetectionModelPath);
            recognition = new InferenceSession(modelSet.RecognitionModelPath);
            return new PaddleOcrEngine(
                new PaddleTextDetector(detection, detectionSettings),
                new PaddleTextRecognizer(recognition, recognitionSettings));
        }
        catch
        {
            detection?.Dispose();
            recognition?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _detector.Dispose();
        _recognizer.Dispose();
    }

    public PaddleOcrReading Read(ReadOnlyMemory<byte> encodedImage)
    {
        RgbImage image = RgbImage.FromEncoded(encodedImage);
        var lines = new List<PaddleOcrLine>();
        foreach (TextBox box in _detector.Detect(image))
        {
            RgbImage crop = image.Crop(box.X, box.Y, box.Width, box.Height);
            if (box.IsTall)
            {
                crop = crop.RotateQuarterTurnCounterClockwise();
            }

            RecognizedText recognized = _recognizer.Recognize(crop);
            if (string.IsNullOrWhiteSpace(recognized.Text))
            {
                continue;
            }

            lines.Add(new PaddleOcrLine(
                recognized.Text,
                recognized.Confidence,
                box.X,
                box.Y,
                box.Width,
                box.Height,
                box.IsTall));
        }

        return new PaddleOcrReading(
            string.Join(Environment.NewLine, lines.Select(line => line.Text)),
            lines);
    }
}

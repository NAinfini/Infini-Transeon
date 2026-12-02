using System.Runtime.Versioning;
using InfiniTranseon.Contracts.Translation;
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

/// <param name="ReadWithVision">True when the vision model read every block it was given.</param>
public sealed record PaddleOcrReading(
    string Text,
    IReadOnlyList<PaddleOcrLine> Lines,
    bool ReadWithVision = false);

/// <summary>
/// The complete PP-OCR pipeline for one language: detect text regions, then recognize each one.
/// The models' own configuration files carry everything that differs between PP-OCR generations.
/// Everything runs in-process on ONNX Runtime, so a machine
/// that has already downloaded the package keeps reading text with no network at all.
///
/// A column of vertical CJK text is detected as one tall region and rotated a quarter turn to be
/// read, as the reference implementation does; the PP-OCRv6 recognizer reads those sideways glyphs
/// (the mock game's vertical scene comes back character-exact), and columns are ordered right to left.
///
/// With a vision reader, the detected lines are grouped into blocks and each block is read whole by
/// the vision model, which reads vertical columns as they stand; the PP-OCRv6 recognizer reads only
/// when the vision model is not available.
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

    public PaddleOcrReading Read(ReadOnlyMemory<byte> encodedImage) =>
        ReadAsync(encodedImage, vision: null, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Detects the text and reads it with <paramref name="vision"/> when given, block by block. When
    /// the vision reader reports that no vision model is loaded, the rest of the image is read with
    /// the PP-OCRv6 recognizer and <see cref="PaddleOcrReading.ReadWithVision"/> is false.
    /// </summary>
    public async ValueTask<PaddleOcrReading> ReadAsync(
        ReadOnlyMemory<byte> encodedImage,
        VisionBlockReader? vision,
        CancellationToken cancellationToken)
    {
        RgbImage image = RgbImage.FromEncoded(encodedImage);
        IReadOnlyList<TextBox> boxes = _detector.Detect(image);
        VisionOcrTuning tuning = VisionOcrTuning.Default;
        var lines = new List<PaddleOcrLine>();
        bool visionRead = vision is not null;
        foreach (List<TextBox> block in VisionTextBlocks.Group(boxes, tuning))
        {
            if (visionRead &&
                await ReadBlockAsync(image, block, vision!, tuning, cancellationToken).ConfigureAwait(false)
                    is { } read)
            {
                lines.AddRange(read);
                continue;
            }

            visionRead = false;
            var recognizedLines = new List<PaddleOcrLine>(block.Count);
            foreach (TextBox box in block)
            {
                RgbImage crop = image.Crop(box.X, box.Y, box.Width, box.Height);
                if (box.IsTall)
                {
                    crop = crop.RotateQuarterTurnCounterClockwise();
                }

                RecognizedText recognized = _recognizer.Recognize(crop);
                if (!string.IsNullOrWhiteSpace(recognized.Text))
                {
                    recognizedLines.Add(Line(recognized.Text, recognized.Confidence, box));
                }
            }

            // The columns of a vertical block are one passage; see ReadBlockAsync.
            if (block[0].IsTall && recognizedLines.Count > 1)
            {
                lines.Add(Line(
                    JoinWrapped([.. recognizedLines.Select(line => line.Text)]),
                    recognizedLines.Average(line => line.Confidence),
                    Union(block),
                    vertical: true));
            }
            else
            {
                lines.AddRange(recognizedLines);
            }
        }

        return new PaddleOcrReading(
            string.Join(Environment.NewLine, lines.Select(line => line.Text)),
            lines,
            visionRead);
    }

    /// <summary>
    /// Reads one block with the vision model. Its lines map one to one onto the detected lines when
    /// the counts agree; when they do not, each detected line is read on its own so that every text
    /// keeps its own box (a name plate the grouping joined to the dialogue stays a separate line).
    /// Null means no vision model is loaded.
    /// </summary>
    private static async ValueTask<List<PaddleOcrLine>?> ReadBlockAsync(
        RgbImage image,
        List<TextBox> block,
        VisionBlockReader vision,
        VisionOcrTuning tuning,
        CancellationToken cancellationToken)
    {
        if (await ReadRegionAsync(image, block, vision, tuning, cancellationToken).ConfigureAwait(false)
            is not { } text)
        {
            return null;
        }

        string[] read = SplitLines(text);
        // The columns of a vertical block are one passage cut by the column height, not separate
        // texts: translated one by one, a column ending mid-word became a wrong fragment. They are
        // read as one text over the whole block, in the order the model read them.
        if (block[0].IsTall && block.Count > 1)
        {
            return read.Length == 0 ? [] : [Line(JoinWrapped(read), block.Average(box => box.Score), Union(block), vertical: true)];
        }

        if (read.Length == block.Count)
        {
            return [.. block.Select((box, index) => Line(read[index], box.Score, box))];
        }

        if (block.Count == 1)
        {
            return read.Length == 0 ? [] : [Line(JoinWrapped(read), block[0].Score, block[0])];
        }

        var lines = new List<PaddleOcrLine>(block.Count);
        foreach (TextBox box in block)
        {
            if (await ReadRegionAsync(image, [box], vision, tuning, cancellationToken).ConfigureAwait(false)
                is not { } one)
            {
                return null;
            }

            if (SplitLines(one) is { Length: > 0 } boxLines)
            {
                lines.Add(Line(JoinWrapped(boxLines), box.Score, box));
            }
        }

        return lines;
    }

    /// <summary>
    /// Crops the boxes' union with a margin and hands it to the vision reader, scaled down when it
    /// is larger than one worker request may carry.
    /// </summary>
    private static ValueTask<string?> ReadRegionAsync(
        RgbImage image,
        IReadOnlyList<TextBox> boxes,
        VisionBlockReader vision,
        VisionOcrTuning tuning,
        CancellationToken cancellationToken)
    {
        int lineSize = boxes.Min(box => box.IsTall ? box.Width : box.Height);
        int margin = (int)Math.Round(lineSize * tuning.Padding);
        int left = Math.Max(0, boxes.Min(box => box.X) - margin);
        int top = Math.Max(0, boxes.Min(box => box.Y) - margin);
        int right = Math.Min(image.Width, boxes.Max(box => box.X + box.Width) + margin);
        int bottom = Math.Min(image.Height, boxes.Max(box => box.Y + box.Height) + margin);
        RgbImage crop = image.Crop(left, top, right - left, bottom - top);
        long pixels = (long)crop.Width * crop.Height;
        if (pixels > LocalWorkerProtocol.MaximumImagePixels)
        {
            double scale = Math.Sqrt((double)LocalWorkerProtocol.MaximumImagePixels / pixels);
            crop = crop.Resize(
                Math.Max(1, (int)(crop.Width * scale)),
                Math.Max(1, (int)(crop.Height * scale)));
        }

        return vision(crop.Width, crop.Height, crop.Pixels, tuning.MaximumOutputCharacters, cancellationToken);
    }

    private static string[] SplitLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Joins the lines the model wrapped one detected line into: directly between two CJK
    /// characters, with a space otherwise.
    /// </summary>
    private static string JoinWrapped(string[] lines) => lines.Aggregate((joined, next) =>
        joined[^1] > '\u2E7F' && next[0] > '\u2E7F' ? joined + next : joined + " " + next);

    private static PaddleOcrLine Line(string text, double confidence, TextBox box, bool? vertical = null) =>
        new(text, confidence, box.X, box.Y, box.Width, box.Height, vertical ?? box.IsTall);

    private static TextBox Union(List<TextBox> boxes)
    {
        int left = boxes.Min(box => box.X);
        int top = boxes.Min(box => box.Y);
        return new TextBox(
            left,
            top,
            boxes.Max(box => box.X + box.Width) - left,
            boxes.Max(box => box.Y + box.Height) - top,
            boxes.Average(box => box.Score));
    }
}

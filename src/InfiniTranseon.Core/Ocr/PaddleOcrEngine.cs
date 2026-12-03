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
    private readonly VisionReadCache _visionReads = new(
        VisionOcrTuning.Default.ReadCacheEntries, VisionOcrTuning.Default.MoveTolerance);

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
    /// Reads one block with the vision model. A single line, or the columns of a vertical block, are
    /// read in one request. The lines of a horizontal block are read one request each, so every text
    /// keeps its own box: read together, the model joined wrapped dialogue lines into one and every
    /// line then had to be read again, which cost more than reading them one by one from the start.
    /// Null means no vision model is loaded.
    /// </summary>
    private async ValueTask<List<PaddleOcrLine>?> ReadBlockAsync(
        RgbImage image,
        List<TextBox> block,
        VisionBlockReader vision,
        VisionOcrTuning tuning,
        CancellationToken cancellationToken)
    {
        if (block.Count == 1 || block[0].IsTall)
        {
            if (await ReadRegionAsync(image, block, vision, tuning, cancellationToken).ConfigureAwait(false)
                is not { } text)
            {
                return null;
            }

            // The columns of a vertical block are one passage cut by the column height, not separate
            // texts: translated one by one, a column ending mid-word became a wrong fragment. They are
            // read as one text over the whole block, in the order the model read them.
            string[] read = SplitLines(text);
            return read.Length == 0 ? [] : [Line(JoinWrapped(read), block.Average(box => box.Score), Union(block),
                vertical: block[0].IsTall)];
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
    private async ValueTask<string?> ReadRegionAsync(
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

        // A block whose pixels were read before gives the same text: the reading is reused, so a
        // change elsewhere on the screen neither reads the unchanged blocks again nor lets the
        // model's reading of them differ from the last one.
        Ink ink = Ink.Of(crop);
        if (_visionReads.Find(ink) is { } known) return known;
        string? text = await vision(crop.Width, crop.Height, crop.Pixels, tuning.MaximumOutputCharacters, cancellationToken)
            .ConfigureAwait(false);
        if (text is not null) _visionReads.Store(ink, text);
        return text;
    }

    /// <summary>
    /// The last readings of block images by the vision model, least recently used out. A block is
    /// known by its ink (see <see cref="Ink"/>), so a line that only moved, as on a scrolled page, is
    /// read from here instead of by the model again.
    /// </summary>
    internal sealed class VisionReadCache(int capacity, int tolerance)
    {
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private long _clock;

        private sealed class Entry(string text, Ink ink)
        {
            public string Text { get; } = text;
            public Ink Ink { get; } = ink;
            public long Used { get; set; }
        }

        public string? Find(Ink ink)
        {
            lock (_entries)
            {
                Entry? found = _entries.GetValueOrDefault(ink.Hash) ?? _entries.Values.FirstOrDefault(entry =>
                    Math.Abs(entry.Ink.Width - ink.Width) <= 2 && Math.Abs(entry.Ink.Height - ink.Height) <= 2 &&
                    ink.Matches(entry.Ink, tolerance));
                if (found is null) return null;
                found.Used = ++_clock;
                return found.Text;
            }
        }

        public void Store(Ink ink, string text)
        {
            if (capacity == 0) return;
            lock (_entries)
            {
                _entries[ink.Hash] = new Entry(text, ink) { Used = ++_clock };
                if (_entries.Count > capacity)
                    _entries.Remove(_entries.MinBy(item => item.Value.Used).Key);
            }
        }
    }

    /// <summary>
    /// The shades (luma) of a block's crop inside the rows and columns of one shade that frame it:
    /// the detector boxes the same line a pixel or two differently wherever it stands. The OCR input
    /// is resampled from the captured window, so a line that only moved also comes back with every
    /// edge shifted by a fraction of a pixel. Two blocks show the same text when each pixel of one
    /// lies within the shades of the other's 3 by 3 neighbourhood at that place, give or take the
    /// tolerance, both ways round: a shift of under a pixel moves no shade further, while a stroke
    /// the other block does not have (a comma's tail beside a full stop, another letter) stands
    /// where the other block is plain.
    /// </summary>
    internal sealed class Ink
    {
        private Ink(int width, int height, byte[] shades, string hash)
        {
            Width = width;
            Height = height;
            Shades = shades;
            Hash = hash;
        }

        public int Width { get; }

        public int Height { get; }

        public byte[] Shades { get; }

        /// <summary>The exact colour pixels inside the frame, for an exact hit.</summary>
        public string Hash { get; }

        public static Ink Of(RgbImage crop)
        {
            byte[] luma = new byte[crop.Width * crop.Height];
            for (int index = 0; index < luma.Length; index++)
                luma[index] = (byte)((crop.Pixels[index * 3] * 299 + crop.Pixels[index * 3 + 1] * 587 +
                    crop.Pixels[index * 3 + 2] * 114 + 500) / 1000);
            bool Plain(int x0, int y0, int x1, int y1)
            {
                byte first = luma[y0 * crop.Width + x0];
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                        if (luma[y * crop.Width + x] != first) return false;
                return true;
            }

            bool PlainRow(int y) => Plain(0, y, crop.Width, y + 1);
            int InkHeight(int y0, int y1)
            {
                while (y0 < y1 && PlainRow(y0)) y0++;
                while (y1 > y0 && PlainRow(y1 - 1)) y1--;
                return y1 - y0;
            }

            int top = 0, bottom = crop.Height, left = 0, right = crop.Width;
            // A line crowding the one above or below brings a sliver of it into the crop, cut by the
            // crop's edge and parted from the line by a plain row. It is left out when it is at most
            // half as high as the rest, so the line is known again whether its crop caught the sliver
            // or not. A tall block is vertical text, where a plain row parts two characters instead.
            if (crop.Width >= crop.Height)
            {
                if (!PlainRow(0))
                {
                    int gap = 1;
                    while (gap < crop.Height && !PlainRow(gap)) gap++;
                    if (gap < crop.Height && gap * 2 <= InkHeight(gap, crop.Height)) top = gap;
                }
                if (!PlainRow(crop.Height - 1))
                {
                    int gap = crop.Height - 2;
                    while (gap >= top && !PlainRow(gap)) gap--;
                    if (gap >= top && (crop.Height - 1 - gap) * 2 <= InkHeight(top, gap)) bottom = gap;
                }
            }
            while (top < bottom && Plain(0, top, crop.Width, top + 1)) top++;
            while (bottom > top && Plain(0, bottom - 1, crop.Width, bottom)) bottom--;
            // A column is plain in the shade of the plain rows around the frame, so a stroke that
            // fills the frame's height (a stem, a bar) is not taken for background.
            int background = top > 0 ? luma[(top - 1) * crop.Width] : bottom < crop.Height ? luma[bottom * crop.Width] : -1;
            bool PlainColumn(int x) => Plain(x, top, x + 1, bottom) && (background < 0 || luma[top * crop.Width + x] == background);
            while (top < bottom && left < right && PlainColumn(left)) left++;
            while (top < bottom && right > left && PlainColumn(right - 1)) right--;
            if (top == bottom || left == right) (top, bottom, left, right) = (0, crop.Height, 0, crop.Width);
            int width = right - left, height = bottom - top;
            // The frame keeps the ring of one pixel around it (the crop's edge repeated where the
            // frame meets it): a glyph edge shifted by a fraction of a pixel fades into that ring.
            byte[] shades = new byte[(width + 2) * (height + 2)];
            for (int y = 0; y < height + 2; y++)
                for (int x = 0; x < width + 2; x++)
                    shades[y * (width + 2) + x] = luma[
                        Math.Clamp(top + y - 1, 0, crop.Height - 1) * crop.Width + Math.Clamp(left + x - 1, 0, crop.Width - 1)];
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(width));
            hash.AppendData(BitConverter.GetBytes(height));
            for (int y = top; y < bottom; y++)
                hash.AppendData(crop.Pixels, (y * crop.Width + left) * 3, width * 3);
            return new Ink(width, height, shades, Convert.ToHexString(hash.GetHashAndReset()));
        }

        /// <summary>Whether the two blocks show the same text, one placed against the other within a pixel.</summary>
        public bool Matches(Ink other, int tolerance)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (Within(this, other, dx, dy, tolerance) && Within(other, this, -dx, -dy, tolerance))
                        return true;
            return false;
        }

        // Every pixel of a, placed at (x + dx, y + dy) in b, lies within b's shades around that place.
        // The two rows or columns the sizes may differ by fall outside b and are held against b's
        // nearest edge, so a sliver of a neighbouring line that one crop caught and the other did not
        // tells the two apart.
        private static bool Within(Ink a, Ink b, int dx, int dy, int tolerance)
        {
            for (int y = 0; y < a.Height; y++)
            {
                int by = y + dy;
                if (by < -2 || by >= b.Height + 2) return false;
                by = Math.Clamp(by, 0, b.Height - 1);
                for (int x = 0; x < a.Width; x++)
                {
                    int bx = x + dx;
                    if (bx < -2 || bx >= b.Width + 2) return false;
                    bx = Math.Clamp(bx, 0, b.Width - 1);
                    int low = 255, high = 0;
                    for (int ny = by; ny <= by + 2; ny++)
                        for (int nx = bx; nx <= bx + 2; nx++)
                        {
                            int shade = b.Shades[ny * (b.Width + 2) + nx];
                            low = Math.Min(low, shade);
                            high = Math.Max(high, shade);
                        }
                    int value = a.Shades[(y + 1) * (a.Width + 2) + x + 1];
                    if (value < low - tolerance || value > high + tolerance) return false;
                }
            }
            return true;
        }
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

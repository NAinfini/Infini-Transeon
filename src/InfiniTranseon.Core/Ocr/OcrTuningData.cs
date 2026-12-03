using System.Text.Json;

namespace InfiniTranseon.Core.Ocr;

/// <summary>Reads the <c>values</c> of an embedded OCR tuning file (id, value, unit, range, description).</summary>
internal static class OcrTuningData
{
    internal static Dictionary<string, double> Read(string resource)
    {
        using Stream stream = typeof(OcrTuningData).Assembly.GetManifestResourceStream(resource) ??
            throw new InvalidDataException($"The OCR tuning data {resource} is missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("values").EnumerateArray()
            .ToDictionary(value => value.GetProperty("id").GetString()!, value => value.GetProperty("value").GetDouble());
    }
}

using System.Text.Json;

namespace InfiniTranseon.ModelWorker;

/// <summary>The values in <c>decoding.json</c>; see that file for units and meaning.</summary>
internal sealed record DecodingTuning(int TranslationSequences)
{
    private const string Resource = "InfiniTranseon.ModelWorker.decoding.json";

    public static DecodingTuning Default { get; } = Load();

    private static DecodingTuning Load()
    {
        using Stream stream = typeof(DecodingTuning).Assembly.GetManifestResourceStream(Resource) ??
            throw new InvalidDataException("The worker's decoding data is missing.");
        Data data = JsonSerializer.Deserialize<Data>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ??
            throw new InvalidDataException("The worker's decoding data is empty.");
        double sequences = data.Values.SingleOrDefault(value => value.Id == "translationSequences")?.Value ??
            throw new InvalidDataException("The worker's decoding value 'translationSequences' is missing.");
        return sequences is >= 1 and <= 64
            ? new DecodingTuning((int)sequences)
            : throw new InvalidDataException("The worker's decoding value 'translationSequences' is outside 1-64.");
    }

    private sealed record Data(Entry[] Values);

    private sealed record Entry(string Id, double Value);
}

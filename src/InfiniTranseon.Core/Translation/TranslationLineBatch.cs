using System.Text.Json;
using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.Core.Translation;

internal static class TranslationLineBatch
{
    internal static TranslationOutput Decode(TranslationOutput output, int sourceCount, bool partial = false)
    {
        string json = output.Text.Trim();
        if (json.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            json = json[7..].Trim();
            if (json.EndsWith("```", StringComparison.Ordinal)) json = json[..^3].TrimEnd();
        }
        var translated = new Dictionary<int, string>();
        var seen = new HashSet<int>();
        try
        {
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json),
                isFinalBlock: !partial, new JsonReaderState(new JsonReaderOptions { MaxDepth = 8 }));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject ||
                !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("translations") ||
                !reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                return partial ? Empty(output) : Invalid(output);
            bool closed = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    closed = reader.Read() && reader.TokenType == JsonTokenType.EndObject && !reader.Read();
                    break;
                }
                if (!JsonDocument.TryParseValue(ref reader, out JsonDocument? document)) break;
                using var itemDocument = document!;
                JsonElement item = itemDocument.RootElement;
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt32(out int index) || index < 0 || index >= sourceCount) continue;
                if (!seen.Add(index)) { translated.Remove(index); continue; }
                if (!item.TryGetProperty("text", out JsonElement text) || text.ValueKind != JsonValueKind.String) continue;
                string value = string.Join(' ', (text.GetString() ?? string.Empty)
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (value.Length > 0) translated.Add(index, value);
            }
            if (!partial && !closed) return Invalid(output);
        }
        catch (JsonException) { return Invalid(output); }

        TranslatedSourceLine[] lines = translated.OrderBy(item => item.Key)
            .Select(item => new TranslatedSourceLine(item.Key, item.Value)).ToArray();
        bool complete = lines.Length == sourceCount;
        return output with
        {
            Text = string.Join('\n', lines.Select(line => line.Text)),
            SourceLines = Array.AsReadOnly(lines),
            StreamCompleted = output.StreamCompleted && complete,
            TerminalErrorCode = output.TerminalErrorCode ?? (partial || complete ? null : "provider.translation.incompleteBatch"),
        };
    }

    private static TranslationOutput Empty(TranslationOutput output) => output with
    {
        Text = string.Empty,
        SourceLines = Array.Empty<TranslatedSourceLine>(),
        StreamCompleted = false,
    };

    private static TranslationOutput Invalid(TranslationOutput output) => output with
    {
        Text = string.Empty,
        SourceLines = Array.Empty<TranslatedSourceLine>(),
        StreamCompleted = false,
        TerminalErrorCode = "provider.translation.invalidBatch",
    };
}

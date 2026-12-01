using System.Text.Json;
using InfiniTranseon.Core.Profiles;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// Reads and writes the App-owned presentation data carried in a <see cref="ProfileDocument"/>'s
/// JSON extension data (the display resolution hint), and projects the profile glossary that Core
/// owns (<see cref="ProfileGlossary"/>) onto the translation contract.
/// </summary>
internal static class ProfileDocumentData
{
    private const string ResolutionKey = "uiResolution";

    public static string ReadResolution(ProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.ExtensionData.TryGetValue(ResolutionKey, out JsonElement element) &&
            element.ValueKind == JsonValueKind.String
                ? element.GetString() ?? string.Empty
                : string.Empty;
    }

    public static ProfileDocument WithResolution(ProfileDocument document, string resolution)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<string, JsonElement> extension = Clone(document.ExtensionData);
        extension[ResolutionKey] = JsonSerializer.SerializeToElement(resolution);
        return document with { ExtensionData = extension };
    }

    public static Contracts.Translation.GlossaryEntry[] ReadTranslationGlossary(ProfileDocument document) =>
        ProfileGlossary.Read(document)
            .Select(entry => new Contracts.Translation.GlossaryEntry(entry.Source, entry.Target))
            .ToArray();

    private static Dictionary<string, JsonElement> Clone(IReadOnlyDictionary<string, JsonElement> source) =>
        new(source, StringComparer.Ordinal);
}

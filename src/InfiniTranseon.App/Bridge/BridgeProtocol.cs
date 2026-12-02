using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniTranseon.App.Bridge;

/// <summary>
/// The page &lt;-&gt; host message protocol, mirrored from src/InfiniTranseon.Web/src/bridge/protocol.ts.
/// BridgeContractTests fails when the version, method names or event names drift apart.
/// </summary>
public static class BridgeProtocol
{
    public const int Version = 1;

    public static IReadOnlyList<string> Methods { get; } =
    [
        "app.hello",
        "app.closeChoice",
        "settings.get",
        "settings.update",
        "languages.list",
        "targets.list",
        "targets.snapshot",
        "targets.thumbnail",
        "ocr.test",
        "ocr.plan",
        "hotkeys.targets",
        "providers.list",
        "providers.setKey",
        "providers.clearKey",
        "providers.test",
        "providers.configure",
        "providers.addCustom",
        "providers.remove",
        "providers.importAdapter",
        "models.list",
        "models.install",
        "models.remove",
        "models.cancel",
        "profiles.list",
        "profiles.saveQuick",
        "profiles.delete",
        "profiles.get",
        "profiles.update",
        "profiles.export",
        "profiles.import",
        "runtime.state",
        "runtime.start",
        "runtime.stop",
        "runtime.setPaused",
        "runtime.setOverlayVisible",
        "runtime.translateNow",
        "runtime.dismiss",
        "runtime.toggleHistoryPanel",
        "runtime.replaySpeech",
        "history.list",
        "glossary.get",
        "glossary.upsert",
        "glossary.remove",
        "glossary.suggest",
        "glossary.accept",
        "glossary.reject",
        "glossary.import",
        "glossary.export",
        "glossary.savePrompt",
        "glossary.activatePrompt",
        "diagnostics.list",
        "speech.voices",
        "update.state",
        "update.check",
        "update.respond",
        "update.install",
    ];

    public static IReadOnlyList<string> Events { get; } =
    [
        "runtime.state",
        "update.state",
        "update.prompt",
        "app.closeRequested",
        "app.openProfile",
        "models.progress",
    ];

    /// <summary>camelCase properties and camelCase enum names, matching the TypeScript shapes.</summary>
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

public sealed record BridgeRequest(int V, string Kind, string Id, string Method, JsonElement Params);

public sealed record BridgeError(string Code, string? Message = null);

public sealed record BridgeResponse(int V, string Kind, string Id, bool Ok, object? Result, BridgeError? Error);

public sealed record BridgeEvent(int V, string Kind, string Event, object? Data);

/// <summary>A failure the page should show by its stable code.</summary>
public sealed class BridgeException(string code, string? message = null) : Exception(message ?? code)
{
    public string Code { get; } = code;
}

using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniTranseon.App.Bridge;

namespace InfiniTranseon.App.Tests;

public sealed class BridgeTests
{
    private static readonly Uri Origin = new("https://app.infinitranseon.example");

    private static string ProtocolTs() => File.ReadAllText(Path.Combine(
        Directory.GetParent(AppSourcePaths.ResourcesFile("en-US"))!.Parent!.Parent!.Parent!.FullName,
        "InfiniTranseon.Web", "src", "bridge", "protocol.ts"));

    private static string[] TsList(string source, string constant) =>
        [.. Regex.Matches(
                Regex.Match(source, constant + @"[^=]*=\s*\[(?<body>[^\]]*)\]").Groups["body"].Value,
                "'([^']+)'")
            .Select(match => match.Groups[1].Value)];

    /// <summary>
    /// The page and the host must agree on the protocol version, every method and every event, and
    /// on the envelope shape the client reads (v, kind, id, ok, result / error.code).
    /// </summary>
    [Fact]
    public async Task Host_and_page_agree_on_the_protocol()
    {
        string ts = ProtocolTs();
        Assert.Equal(
            BridgeProtocol.Version,
            int.Parse(Regex.Match(ts, @"PROTOCOL_VERSION\s*=\s*(\d+)").Groups[1].Value));
        Assert.Equal(BridgeProtocol.Methods.Order(), TsList(ts, "METHOD_NAMES").Order());
        Assert.Equal(BridgeProtocol.Events.Order(), TsList(ts, "EVENT_NAMES").Order());

        var dispatcher = new BridgeDispatcher(Origin, (_, _) => { });
        dispatcher.Register("app.hello", _ => Task.FromResult(new { ProtocolVersion = BridgeProtocol.Version }));
        string? reply = await dispatcher.HandleAsync(
            "https://app.infinitranseon.example/index.html",
            """{"v":1,"kind":"request","id":"7","method":"app.hello","params":{}}""",
            CancellationToken.None);
        using JsonDocument response = JsonDocument.Parse(reply!);
        JsonElement root = response.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("response", root.GetProperty("kind").GetString());
        Assert.Equal("7", root.GetProperty("id").GetString());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("result").GetProperty("protocolVersion").GetInt32());

        string? failure = await dispatcher.HandleAsync(
            "https://app.infinitranseon.example/index.html",
            """{"v":1,"kind":"request","id":"8","method":"no.such","params":{}}""",
            CancellationToken.None);
        using JsonDocument failed = JsonDocument.Parse(failure!);
        Assert.False(failed.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("bridge.unknownMethod", failed.RootElement.GetProperty("error").GetProperty("code").GetString());

        // Typed parameters arrive as the page sends them: camelCase names, enums as camelCase strings, null as "default".
        ProviderConfigureParams? received = null;
        dispatcher.Register<ProviderConfigureParams, SavedDto>("providers.configure", (p, _) =>
        {
            received = p;
            return Task.FromResult(new SavedDto(true));
        });
        string? configured = await dispatcher.HandleAsync(
            "https://app.infinitranseon.example/index.html",
            """{"v":1,"kind":"request","id":"9","method":"providers.configure","params":{"providerId":"openai","endpoint":null,"model":"gpt-4.1-mini","reasoningEffort":"high","apiKey":null}}""",
            CancellationToken.None);
        using JsonDocument configuredReply = JsonDocument.Parse(configured!);
        Assert.True(configuredReply.RootElement.GetProperty("result").GetProperty("saved").GetBoolean());
        Assert.Equal(
            new ProviderConfigureParams("openai", null, "gpt-4.1-mini", Contracts.Translation.ModelReasoningEffort.High, null),
            received);
    }

    /// <summary>
    /// Only the app's own virtual host may call in. A message from any other origin — including a
    /// look-alike host, another scheme or port — gets no answer, never reaches a handler, and is
    /// recorded once.
    /// </summary>
    [Fact]
    public async Task Message_from_a_foreign_origin_is_rejected()
    {
        var rejections = new List<string>();
        bool handled = false;
        var dispatcher = new BridgeDispatcher(Origin, (code, _) => rejections.Add(code));
        dispatcher.Register("settings.get", _ =>
        {
            handled = true;
            return Task.FromResult<object?>(null);
        });
        const string message = """{"v":1,"kind":"request","id":"1","method":"settings.get","params":{}}""";

        foreach (string source in new[]
                 {
                     "https://evil.example/index.html",
                     "https://app.infinitranseon.example.evil.example/",
                     "http://app.infinitranseon.example/index.html",
                     "https://app.infinitranseon.example:8443/index.html",
                     "about:blank",
                 })
        {
            Assert.Null(await dispatcher.HandleAsync(source, message, CancellationToken.None));
        }
        Assert.Null(await dispatcher.HandleAsync("https://evil.example/other", message, CancellationToken.None));

        Assert.False(handled);
        Assert.Equal(5, rejections.Count);
        Assert.All(rejections, code => Assert.Equal("bridge.origin.rejected", code));
    }
}

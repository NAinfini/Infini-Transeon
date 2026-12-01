using System.Text.Json;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.Core.Runtime;

namespace InfiniTranseon.App.Bridge;

/// <summary>
/// Routes page requests to handlers and shapes their responses. WinUI-free: the host hands it the
/// message source and text, and posts back whatever it returns.
///
/// The security boundary is the origin: only a document served from the app's own virtual host may
/// call in. A message from anywhere else (a navigation the host failed to block, an injected frame)
/// is dropped without a response and recorded once per origin.
/// </summary>
public sealed class BridgeDispatcher
{
    private readonly Uri _allowedOrigin;
    private readonly Action<string, string> _recordRejection;
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> _handlers =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _rejectedOrigins = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="allowedOrigin">The only accepted origin, e.g. https://app.infinitranseon.example.</param>
    /// <param name="recordRejection">Called once per distinct rejected origin with (code, origin).</param>
    public BridgeDispatcher(Uri allowedOrigin, Action<string, string> recordRejection)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigin);
        ArgumentNullException.ThrowIfNull(recordRejection);
        _allowedOrigin = allowedOrigin;
        _recordRejection = recordRejection;
    }

    public void Register<TParams, TResult>(string method, Func<TParams, CancellationToken, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(method, async (parameters, cancellationToken) =>
        {
            TParams value = parameters.Deserialize<TParams>(BridgeProtocol.Json) ??
                throw new BridgeException("bridge.invalidParams");
            return await handler(value, cancellationToken).ConfigureAwait(true);
        });
    }

    public void Register<TResult>(string method, Func<CancellationToken, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(method, async (_, cancellationToken) => await handler(cancellationToken).ConfigureAwait(true));
    }

    /// <summary>Fails fast when the handlers and <see cref="BridgeProtocol.Methods"/> disagree.</summary>
    public void EnsureComplete()
    {
        string[] missing = [.. BridgeProtocol.Methods.Where(method => !_handlers.ContainsKey(method))];
        string[] extra = [.. _handlers.Keys.Where(method => !BridgeProtocol.Methods.Contains(method))];
        if (missing.Length > 0 || extra.Length > 0)
            throw new InvalidOperationException(
                $"Bridge handlers do not match the protocol. Missing: [{string.Join(", ", missing)}]; " +
                $"unknown: [{string.Join(", ", extra)}].");
    }

    public bool IsAllowedSource(string? source) =>
        Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) &&
        string.Equals(uri.Scheme, _allowedOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.Host, _allowedOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == _allowedOrigin.Port;

    /// <summary>
    /// Handles one message. Returns the response JSON to post back, or null when the message is not
    /// answered: a foreign origin, or a message that carries no request id to answer.
    /// </summary>
    public async Task<string?> HandleAsync(string? source, string message, CancellationToken cancellationToken)
    {
        if (!IsAllowedSource(source))
        {
            string origin = Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && uri.Authority.Length > 0
                ? uri.GetLeftPart(UriPartial.Authority)
                : source ?? "(none)";
            if (_rejectedOrigins.Add(origin))
                _recordRejection("bridge.origin.rejected", origin);
            return null;
        }

        BridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<BridgeRequest>(message, BridgeProtocol.Json);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request is null || request.Kind != "request" || string.IsNullOrEmpty(request.Id))
        {
            if (_rejectedOrigins.Add("malformed:" + source))
                _recordRejection("bridge.message.malformed", source!);
            return null;
        }

        if (request.V != BridgeProtocol.Version)
            return Failure(request.Id, new BridgeError("bridge.versionMismatch"));
        if (!_handlers.TryGetValue(request.Method, out var handler))
            return Failure(request.Id, new BridgeError("bridge.unknownMethod", request.Method));

        try
        {
            object? result = await handler(request.Params, cancellationToken).ConfigureAwait(true);
            return Serialize(new BridgeResponse(BridgeProtocol.Version, "response", request.Id, true, result, null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Failure(request.Id, ErrorOf(exception));
        }
    }

    public static string Event(string name, object? data)
    {
        if (!BridgeProtocol.Events.Contains(name))
            throw new ArgumentException($"Unknown bridge event '{name}'.", nameof(name));
        return Serialize(new BridgeEvent(BridgeProtocol.Version, "event", name, data));
    }

    /// <summary>
    /// Stable code for the page. Services signal failures with codes in their messages
    /// (e.g. "engine.runtime.notRunning"); anything that is not a code travels as bridge.failed with
    /// its message, so a new failure is still identifiable.
    /// </summary>
    public static BridgeError ErrorOf(Exception exception) => exception switch
    {
        BridgeException bridge => new BridgeError(bridge.Code, bridge.Message == bridge.Code ? null : bridge.Message),
        WorkbenchValidationException validation => new BridgeError(
            validation.Issues.FirstOrDefault()?.Code ?? "profile.invalid",
            string.Join(", ", validation.Issues.Select(issue => issue.Code).Distinct())),
        EngineRuntimeCommandRejectedException rejected => new BridgeError(rejected.ErrorCode),
        EngineHostNotFoundException notFound => new BridgeError(notFound.LocalizationKey),
        EngineStartException start => new BridgeError(start.LocalizationKey, start.Detail),
        JsonException => new BridgeError("bridge.invalidParams", exception.Message),
        _ when LooksLikeCode(exception.Message) => new BridgeError(exception.Message),
        _ => new BridgeError("bridge.failed", exception.Message),
    };

    private static bool LooksLikeCode(string message) =>
        message.Length is > 2 and < 96 &&
        message.Contains('.') &&
        message.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private void Add(string method, Func<JsonElement, CancellationToken, Task<object?>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (!_handlers.TryAdd(method, handler))
            throw new InvalidOperationException($"Bridge method '{method}' is registered twice.");
    }

    private static string Failure(string id, BridgeError error) =>
        Serialize(new BridgeResponse(BridgeProtocol.Version, "response", id, false, null, error));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, BridgeProtocol.Json);
}

using System.Net;

namespace InfiniTranseon.Contracts.Security;

/// <summary>
/// The one rule for where a provider request (and the key bound to it) may go: HTTPS to any host,
/// or plain HTTP only to a server on this PC (a loopback IP literal or exactly "localhost"), so local
/// LLM servers work without exposing a key to the network. User info, query and fragment are never allowed.
/// </summary>
public static class ProviderEndpointRule
{
    /// <summary>True for HTTPS, or HTTP to a loopback host when <paramref name="allowLoopbackHttp"/> is set.</summary>
    public static bool IsAllowedOrigin(string scheme, string host, bool allowLoopbackHttp)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(host);
        if (scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return true;
        return allowLoopbackHttp &&
            scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            IsLoopbackHost(host);
    }

    /// <summary>An absolute endpoint with a host, an allowed origin, and no user info, query or fragment.</summary>
    public static bool IsAllowedEndpoint(Uri endpoint, bool allowLoopbackHttp)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.IsAbsoluteUri &&
            !string.IsNullOrWhiteSpace(endpoint.IdnHost) &&
            IsAllowedOrigin(endpoint.Scheme, endpoint.IdnHost, allowLoopbackHttp) &&
            string.IsNullOrEmpty(endpoint.UserInfo) &&
            string.IsNullOrEmpty(endpoint.Query) &&
            string.IsNullOrEmpty(endpoint.Fragment);
    }

    /// <summary>Exactly "localhost", or an IPv4/IPv6 literal in the loopback range; never a name that merely looks like one.</summary>
    public static bool IsLoopbackHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        string literal = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        return (Uri.CheckHostName(literal) is UriHostNameType.IPv4 or UriHostNameType.IPv6) &&
            IPAddress.TryParse(literal, out IPAddress? address) &&
            IPAddress.IsLoopback(address);
    }
}

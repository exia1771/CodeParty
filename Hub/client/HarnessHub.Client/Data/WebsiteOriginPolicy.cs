using System.Globalization;
using System.Net;
using System.Net.Sockets;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>
/// Shared origin validation and normalization helpers across Browser Use site authorizations
/// (strict public HTTPS) and Website Account vault entries (valid http:// or https:// including intranet).
/// </summary>
internal static class WebsiteOriginPolicy
{
    private static readonly IdnMapping Idn = new();

    /// <summary>
    /// Normalizes a website-account storage origin (permits public and intranet/localhost http:// or https://).
    /// </summary>
    public static bool TryNormalizeWebsiteStorageOrigin(string? raw, out string normalized, out string domain)
    {
        normalized = string.Empty;
        domain = string.Empty;

        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length > BrowserSiteLimits.MaxOriginLength) return false;
        if (trimmed.Contains('?') || trimmed.Contains('#') || trimmed.Contains('*')) return false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !uri.IsAbsoluteUri) return false;
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https")) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.AbsolutePath is not ("" or "/")) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (uri.Port <= 0) return false;

        string normalizedHost;
        if (uri.HostNameType == UriHostNameType.IPv6)
        {
            var rawIpv6 = uri.DnsSafeHost.Trim('[', ']');
            if (!IPAddress.TryParse(rawIpv6, out var ipv6)) return false;
            normalizedHost = $"[{ipv6}]";
            domain = normalizedHost;
        }
        else if (uri.HostNameType == UriHostNameType.IPv4)
        {
            if (!IPAddress.TryParse(uri.Host, out var ipv4)) return false;
            normalizedHost = ipv4.ToString();
            domain = normalizedHost;
        }
        else
        {
            var host = uri.DnsSafeHost.Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(host)) return false;
            try
            {
                normalizedHost = Idn.GetAscii(host).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(normalizedHost) || normalizedHost.Contains("..", StringComparison.Ordinal))
                return false;
            domain = normalizedHost;
        }

        var isDefaultPort = (scheme == "http" && uri.Port == 80) || (scheme == "https" && uri.Port == 443);
        normalized = isDefaultPort
            ? $"{scheme}://{normalizedHost}"
            : $"{scheme}://{normalizedHost}:{uri.Port}";
        return normalized.Length <= BrowserSiteLimits.MaxOriginLength;
    }

    /// <summary>
    /// Normalizes HTTPS storage origins only (accepts intranet/localhost https://; rejects http://).
    /// Use <see cref="TryNormalizeAuthorizedBrowserOrigin"/> for Browser Use site authorizations and grants.
    /// </summary>
    public static bool TryNormalizeHttpsOrigin(string? raw, out string normalized, out string domain)
    {
        if (!TryNormalizeWebsiteStorageOrigin(raw, out normalized, out domain)) return false;
        return normalized.StartsWith("https://", StringComparison.Ordinal);
    }

    /// <summary>
    /// Strict public HTTPS origin check used for Browser Use site authorizations and browser_login grants
    /// (rejects http://, localhost, .local, single-label hosts, and private/loopback IP addresses).
    /// </summary>
    public static bool TryNormalizeAuthorizedBrowserOrigin(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (!TryNormalizeHttpsOrigin(raw, out var candidate, out var domain)) return false;
        if (IsPrivateOrLocalHost(domain)) return false;
        normalized = candidate;
        return true;
    }

    public static bool IsHttpOrigin(string? normalizedOrigin) =>
        !string.IsNullOrWhiteSpace(normalizedOrigin)
        && normalizedOrigin.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    public static bool IsHttpsOrigin(string? normalizedOrigin) =>
        !string.IsNullOrWhiteSpace(normalizedOrigin)
        && normalizedOrigin.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrivateOrLocalHost(string domain)
    {
        var bare = domain.Trim('[', ']').ToLowerInvariant();
        if (bare == "localhost"
            || bare.EndsWith(".localhost", StringComparison.Ordinal)
            || bare.EndsWith(".local", StringComparison.Ordinal)
            || bare.EndsWith(".internal", StringComparison.Ordinal)
            || bare.EndsWith(".home.arpa", StringComparison.Ordinal))
        {
            return true;
        }

        if (IPAddress.TryParse(bare, out var address))
        {
            return IsPrivateOrNonPublicIp(address);
        }

        return !bare.Contains('.', StringComparison.Ordinal);
    }

    private static bool IsPrivateOrNonPublicIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] is 0 or 10 or 127) return true;
            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return true;
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] >= 224) return true;
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.IPv6None)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = address.GetAddressBytes();
            return (bytes[0] & 0xFE) == 0xFC;
        }

        return true;
    }
}

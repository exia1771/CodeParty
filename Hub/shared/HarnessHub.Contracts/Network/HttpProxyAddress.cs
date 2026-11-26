using System.Globalization;
using System.Net;

namespace HarnessHub.Contracts.Network;

/// <summary>Common explicit HTTP proxy address syntax for desktop and tenant outbound configuration.</summary>
public static class HttpProxyAddress
{
    public static bool TryNormalize(string? value, out string? normalized)
    {
        normalized = null;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || !text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || text.IndexOfAny(['@', '?', '#', '\\']) >= 0)
            return false;
        var authority = text[7..];
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.Contains('/')) return false;
        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            return false;
        var hostText = authority[..colon];
        if (hostText.StartsWith('['))
        {
            if (!hostText.EndsWith(']') || !IPAddress.TryParse(hostText[1..^1], out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || hostText.Contains('%'))
                return false;
        }
        else if (hostText.Contains(':') || Uri.CheckHostName(hostText) == UriHostNameType.Unknown) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            string.IsNullOrEmpty(uri.Host) || uri.Port != port || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host.Trim('[', ']')}]" : uri.IdnHost;
        normalized = $"http://{host}:{port.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }
}

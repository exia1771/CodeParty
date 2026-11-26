using System.Net;
using HarnessHub.Contracts.Network;

namespace HarnessHub.Remote;

public enum DesktopProxyMode { Direct = 0, Http = 1 }

/// <summary>Explicit desktop transport settings. Never reads machine or environment proxy settings.</summary>
public sealed record DesktopProxyOptions
{
    public DesktopProxyMode Mode { get; init; } = DesktopProxyMode.Direct;
    public string? Address { get; init; }

    public static bool TryNormalizeAddress(string? value, out string? normalized)
        => HttpProxyAddress.TryNormalize(value, out normalized);

    public static bool IsLoopbackTarget(Uri target)
    {
        if (!target.IsAbsoluteUri) return false;
        var host = target.Host.Trim('[', ']');
        if (host.EndsWith('.')) host = host[..^1];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }

    internal DesktopProxyOptions Normalize()
    {
        if (Mode == DesktopProxyMode.Direct) return this with { Address = null };
        if (Mode != DesktopProxyMode.Http || !TryNormalizeAddress(Address, out var address))
            throw new ArgumentException("The HTTP proxy configuration is invalid.", "proxy");
        return this with { Address = address };
    }
}

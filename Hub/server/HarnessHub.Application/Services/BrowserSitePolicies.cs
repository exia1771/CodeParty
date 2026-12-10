using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class BrowserSitePolicies
{
    internal static bool TryNormalizeSiteOrigin(string? origin, bool allowLoopback, out string? normalizedOrigin)
    {
        normalizedOrigin = null;
        if (string.IsNullOrEmpty(origin) || origin.Length > BrowserSiteLimits.MaxOriginLength ||
            origin.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            origin.Contains('\\', StringComparison.Ordinal) ||
            origin.Contains('?', StringComparison.Ordinal) ||
            origin.Contains('#', StringComparison.Ordinal))
            return false;

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/") return false;
        return TryExtractSafeOrigin(uri, allowLoopback, out normalizedOrigin) &&
            normalizedOrigin!.Length <= BrowserSiteLimits.MaxOriginLength;
    }

    internal static bool TryNormalizeExternalEntry(string? entry, bool allowLoopback, out string? normalizedOrigin)
    {
        normalizedOrigin = null;
        if (string.IsNullOrEmpty(entry) || entry.Length > 512 ||
            entry.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            entry.Contains('\\', StringComparison.Ordinal) ||
            entry.Contains('?', StringComparison.Ordinal) ||
            entry.Contains('#', StringComparison.Ordinal))
            return false;

        if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri)) return false;
        return TryExtractSafeOrigin(uri, allowLoopback, out normalizedOrigin) &&
            normalizedOrigin!.Length <= BrowserSiteLimits.MaxOriginLength;
    }

    internal static bool TryExtractSafeOrigin(Uri uri, bool allowLoopback, out string? normalizedOrigin)
    {
        normalizedOrigin = null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (uri.Port is <= 0 or > 65535) return false;

        var scheme = uri.Scheme.ToLowerInvariant();
        var rawHost = (string.IsNullOrEmpty(uri.IdnHost) ? uri.Host : uri.IdnHost).ToLowerInvariant();
        if (string.IsNullOrEmpty(rawHost) || rawHost.EndsWith('.')) return false;
        if (rawHost == "invalid" || rawHost.EndsWith(".invalid", StringComparison.Ordinal) ||
            rawHost == "localhost.localdomain" || rawHost.EndsWith(".local", StringComparison.Ordinal) ||
            rawHost.EndsWith(".internal", StringComparison.Ordinal))
            return false;

        var ipHost = rawHost.Length >= 2 && rawHost[0] == '[' && rawHost[^1] == ']' ? rawHost[1..^1] : rawHost;
        var isExplicitLoopbackLiteral = ipHost is "127.0.0.1" or "localhost" or "::1";
        var isLoopbackAllowed = allowLoopback && isExplicitLoopbackLiteral;

        if (scheme == "http")
        {
            if (!isLoopbackAllowed) return false;
        }
        else if (scheme == "https")
        {
            var isPrivateHostname = rawHost == "localhost" || rawHost.EndsWith(".localhost", StringComparison.Ordinal);
            var isPrivateIp = IPAddress.TryParse(ipHost, out var parsedIp) && IsPrivateOrSpecialIp(parsedIp);
            if ((isPrivateHostname || isPrivateIp) && !isLoopbackAllowed)
                return false;
        }
        else
        {
            return false;
        }

        var formattedHost = uri.HostNameType == UriHostNameType.IPv6 && !rawHost.StartsWith('[')
            ? $"[{rawHost}]"
            : rawHost;
        normalizedOrigin = uri.IsDefaultPort ? $"{scheme}://{formattedHost}" : $"{scheme}://{formattedHost}:{uri.Port}";
        return true;
    }

    internal static IReadOnlyList<BrowserSiteAuthorization> NormalizeAndValidateSites(
        IReadOnlyList<BrowserSiteAuthorization>? sites,
        bool allowLoopback)
    {
        if (sites is null)
            throw Fail.Validation("A browser site list is required.", "sites");
        if (sites.Count > BrowserSiteLimits.MaxSites)
            throw Fail.Validation($"At most {BrowserSiteLimits.MaxSites} approved browser sites are allowed.", "sites");

        var normalized = new List<BrowserSiteAuthorization>(sites.Count);
        var seenSites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in sites)
        {
            if (site is null || !TryNormalizeSiteOrigin(site.Origin, allowLoopback, out var normalizedOrigin) || normalizedOrigin is null)
                throw Fail.Validation("Browser site origin must be a valid normalized HTTPS origin.", "sites");
            if (!seenSites.Add(normalizedOrigin))
                throw Fail.Validation($"Duplicate browser site origin '{normalizedOrigin}'.", "sites");

            // Resource origins are optional: an approved site may load its own public CDN/font/API
            // traffic without the user enumerating hosts. Older desktops still send explicit lists;
            // keep accepting and storing them for compatibility, but never require one.
            var requestedResources = site.ResourceOrigins;
            if (requestedResources is { Count: > BrowserSiteLimits.MaxResourceOriginsPerSite })
                throw Fail.Validation($"At most {BrowserSiteLimits.MaxResourceOriginsPerSite} resource origins are allowed per site.", "sites");

            var resources = new List<string>(requestedResources?.Count ?? 0);
            var seenResources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var resource in requestedResources ?? [])
            {
                if (!TryNormalizeSiteOrigin(resource, allowLoopback, out var normalizedResource) || normalizedResource is null)
                    throw Fail.Validation("Browser resource origin must be a valid normalized HTTPS origin.", "sites");
                if (normalizedResource != normalizedOrigin && seenResources.Add(normalizedResource))
                    resources.Add(normalizedResource);
            }

            normalized.Add(new BrowserSiteAuthorization
            {
                Origin = normalizedOrigin,
                ResourceOrigins = resources
            });
        }

        return normalized;
    }

    internal static string? Serialize(IReadOnlyList<BrowserSiteAuthorization> sites) =>
        sites.Count == 0 ? null : JsonSerializer.Serialize(sites, HarnessJson.Options);

    internal static IReadOnlyList<BrowserSiteAuthorization> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<BrowserSiteAuthorization>();
        try
        {
            return JsonSerializer.Deserialize<BrowserSiteAuthorization[]>(json, HarnessJson.Options)
                ?? Array.Empty<BrowserSiteAuthorization>();
        }
        catch (JsonException)
        {
            return Array.Empty<BrowserSiteAuthorization>();
        }
    }

    internal static BrowserSiteAuthorizationSetView ToView(Guid projectId, Guid membershipId, Guid branchId, IRouteSession? route) => new()
    {
        ProjectId = projectId,
        MembershipId = membershipId,
        BranchId = branchId,
        Revision = route?.BrowserSitesRevision ?? 0L,
        Sites = Deserialize(route?.BrowserSitesJson)
    };

    private static bool IsPrivateOrSpecialIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] is 0 or 10 or 127) return true;
            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return true;
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) return true;
            if (bytes[0] == 198 && bytes[1] is 18 or 19) return true;
            return bytes[0] >= 224;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None) ||
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return true;
            var first = address.GetAddressBytes()[0];
            return (first & 0xfe) == 0xfc;
        }

        return true;
    }
}

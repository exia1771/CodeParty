using System.Net.Http.Headers;
using HarnessHub.Application;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using Microsoft.AspNetCore.Http;

namespace HarnessHub.Transports.Http;

internal static class TransportGuards
{
    public static void ValidateHostAndOrigin(HttpContext context, HarnessHubServerOptions options)
    {
        var host = context.Request.Host.Host;
        if (string.IsNullOrEmpty(host) ||
            !options.AllowedHosts.Any(allowed => string.Equals(allowed, host, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(BusinessErrorCodes.Forbidden, "The Host header is not allowed.");
        }

        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) &&
            !options.AllowedOrigins.Any(allowed => string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(BusinessErrorCodes.Forbidden, "The browser origin is not allowed.");
        }
    }

    public static string RequireBearer(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!AuthenticationHeaderValue.TryParse(authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter))
        {
            throw new BusinessException(BusinessErrorCodes.Unauthenticated, "A bearer token is required.");
        }

        return header.Parameter;
    }
}

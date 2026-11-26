using System.Globalization;
using HarnessHub.Application.Updates;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace HarnessHub.Transports;

/// <summary>
/// Public update delivery. These routes intentionally sit outside the connector/desktop
/// authentication groups so a desktop can check for a newer package before it has connected,
/// and so the tenant gateway can serve the same release without starting a worker.
/// </summary>
public static class UpdateEndpoints
{
    public static IEndpointRouteBuilder MapHarnessHubUpdateEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
            UpdateManifest.InstallerPath,
            (UpdateCatalog catalog, HttpContext context) => Latest(catalog, context));
        endpoints.MapGet(
            UpdateManifest.PortablePath,
            (UpdateCatalog catalog, HttpContext context) => Latest(catalog, context, portable: true));
        endpoints.MapGet(
            "/updates/packages/{fileName}",
            (string fileName, UpdateCatalog catalog, HttpContext context) => Package(catalog, fileName, context));
        return endpoints;
    }

    public static IResult Latest(UpdateCatalog catalog, HttpContext context, bool portable = false)
    {
        if (!catalog.TryReadManifest(out var manifest, out _, portable))
        {
            // A first portable release can appear after an earlier 404.
            if (portable) context.Response.Headers.CacheControl = "no-cache, no-store";
            return Results.Json(
                new { error = "UPDATE_NOT_CONFIGURED" },
                HarnessJson.Options,
                statusCode: StatusCodes.Status404NotFound);
        }

        // The manifest is small but must reflect a freshly copied release immediately.
        context.Response.Headers.CacheControl = "no-cache, no-store";
        return Results.Json(manifest, HarnessJson.Options);
    }

    public static IResult Package(UpdateCatalog catalog, string fileName, HttpContext context)
    {
        if (!catalog.TryResolvePackage(fileName, out var file))
        {
            return Results.NotFound();
        }

        var etagValue = string.Create(
            CultureInfo.InvariantCulture,
            $"\"{file.Size:x}-{file.LastModified.UtcTicks:x}\"");
        context.Response.Headers.CacheControl = "public, max-age=86400";
        return Results.File(
            file.Path,
            file.ContentType,
            fileDownloadName: fileName,
            lastModified: file.LastModified,
            entityTag: new EntityTagHeaderValue(etagValue),
            enableRangeProcessing: true);
    }
}

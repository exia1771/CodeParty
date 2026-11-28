using HarnessHub.Application.Diagnostics;
using HarnessHub.Transports.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HarnessHub.Transports.Diagnostics;

/// <summary>
/// Correlates one HTTP request with its result code and storage phase timings. It records route
/// templates, never concrete paths or query strings, so project and message ids stay out of logs.
/// </summary>
public sealed class RequestDiagnosticsMiddleware(RequestDelegate next, RequestDiagnostics diagnostics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var requestId = ApiResults.RequestId(context);
        context.Response.Headers["X-Request-Id"] = requestId;

        var endpoint = context.GetEndpoint() as RouteEndpoint;
        var route = string.IsNullOrWhiteSpace(endpoint?.RoutePattern.RawText)
            ? "unmatched"
            : endpoint.RoutePattern.RawText;

        // Route values are raw caller input. The desktop endpoint adds canonical service/operation
        // names only after it validates them against the desktop contract.
        using var scope = diagnostics.Begin(requestId, context.Request.Method, route);
        var failed = false;
        var aborted = false;
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            aborted = true;
            throw;
        }
        catch (Exception)
        {
            failed = true;
            throw;
        }
        finally
        {
            var status = failed && !context.Response.HasStarted
                ? StatusCodes.Status500InternalServerError
                : context.Response.StatusCode;
            var stream = context.Response.ContentType?.StartsWith(
                "text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
            var resultCode = context.Items.TryGetValue(RequestDiagnostics.ResultCodeItem, out var code)
                && code is string text
                    ? text
                    : null;
            scope.Complete(status, resultCode, stream, aborted);
        }
    }
}

public static class RequestDiagnosticsExtensions
{
    /// <summary>Adds the tenant request diagnostics middleware. Call it after routing.</summary>
    public static IApplicationBuilder UseHarnessHubRequestDiagnostics(this IApplicationBuilder app)
    {
        app.UseMiddleware<Http.RequestLanguageMiddleware>();
        app.UseMiddleware<RequestDiagnosticsMiddleware>();
        return app;
    }
}

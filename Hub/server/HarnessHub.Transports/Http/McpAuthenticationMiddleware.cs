using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Localization;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Localization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports.Http;

/// <summary>
/// The MCP SDK maps its endpoint internally and does not expose a RouteHandlerBuilder, so its
/// requests are authenticated by a branch middleware rather than the API endpoint filter.
/// </summary>
internal sealed class McpAuthenticationMiddleware
{
    private readonly RequestDelegate next;
    private readonly IConnectorAuthenticator authenticator;
    private readonly IPrincipalAccessor accessor;
    private readonly HarnessHubServerOptions options;
    private readonly ILogger<McpAuthenticationMiddleware> logger;

    public McpAuthenticationMiddleware(
        RequestDelegate next,
        IConnectorAuthenticator authenticator,
        IPrincipalAccessor accessor,
        HarnessHubServerOptions options,
        ILogger<McpAuthenticationMiddleware> logger)
    {
        this.next = next;
        this.authenticator = authenticator;
        this.accessor = accessor;
        this.options = options;
        this.logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        using var languageScope = RequestLanguageContext.BeginScope(
            HarnessLanguage.ParseAcceptLanguage(context.Request.Headers.AcceptLanguage.ToString()));
        context.Response.Headers["X-Request-Id"] = ApiResults.RequestId(context);

        try
        {
            TransportGuards.ValidateHostAndOrigin(context, options);
            var token = TransportGuards.RequireBearer(context);
            var principal = await authenticator.AuthenticateAsync(token, context.RequestAborted);
            RequestBodyLimit.Apply(context);

            using var scope = accessor.Push(principal);
            context.Items["harnesshub.principal"] = principal;
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await WriteErrorAsync(context, RequestBodyLimit.Exceeded());
        }
        catch (JsonException)
        {
            await WriteErrorAsync(
                context,
                new BusinessException(BusinessErrorCodes.ValidationError, "The request body is not valid contract JSON."));
        }
        catch (BusinessException exception)
        {
            await WriteErrorAsync(context, exception);
        }
        catch (Exception exception)
        {
            logger.LogError(
                "Unhandled MCP request failure {RequestId} {ErrorType}",
                ApiResults.RequestId(context),
                exception.GetType().Name);
            await WriteErrorAsync(
                context,
                new BusinessException(BusinessErrorCodes.InternalError, "An unexpected server error occurred."));
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, BusinessException exception)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        var result = ApiResults.FromError(context, exception);
        await result.ExecuteAsync(context);
    }
}

internal sealed class McpAuthenticationStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return application =>
        {
            application.UseWhen(
                context => context.Request.Path.StartsWithSegments("/mcp"),
                branch => branch.UseMiddleware<McpAuthenticationMiddleware>());
            next(application);
        };
    }
}

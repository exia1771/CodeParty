using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports.Http;

/// <summary>
/// Authenticates every business HTTP request with a bearer connector token, checks the
/// Host / Origin allowlists and arms the request-scoped principal. Loopback is not trust.
/// </summary>
internal sealed class ConnectorAuthenticationFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers["X-Request-Id"] = ApiResults.RequestId(context);

        try
        {
            var options = context.RequestServices.GetRequiredService<HarnessHubServerOptions>();
            TransportGuards.ValidateHostAndOrigin(context, options);

            var storage = context.RequestServices.GetRequiredService<IStorageInitializer>();
            if (!storage.IsInitialized)
            {
                try
                {
                    await storage.InitializeAsync(context.RequestAborted);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.StorageBusy,
                        "Local storage is not ready; retry shortly.",
                        retryable: true,
                        innerException: exception);
                }
            }

            RequestBodyLimit.Apply(context);

            var token = TransportGuards.RequireBearer(context);
            var authenticator = context.RequestServices.GetRequiredService<IConnectorAuthenticator>();
            var principal = await authenticator.AuthenticateAsync(token, context.RequestAborted);

            var accessor = context.RequestServices.GetRequiredService<IPrincipalAccessor>();
            using var scope = accessor.Push(principal);
            context.Items["harnesshub.principal"] = principal;

            return await next(invocation);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ApiResults.FromError(context, RequestBodyLimit.Exceeded());
        }
        catch (BusinessException exception)
        {
            return ApiResults.FromError(context, exception);
        }
        catch (JsonException)
        {
            return ApiResults.FromError(
                context,
                new BusinessException(BusinessErrorCodes.ValidationError, "The request body is not valid contract JSON."));
        }
        catch (Exception exception)
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("HarnessHub.Http");
            logger.LogError(
                "Unhandled transport failure {RequestId} {ErrorType}",
                ApiResults.RequestId(context),
                exception.GetType().Name);

            return ApiResults.FromError(
                context,
                new BusinessException(BusinessErrorCodes.InternalError, "An unexpected server error occurred."));
        }
    }

    private static void ValidateHostAndOrigin(HttpContext context, HarnessHubServerOptions options)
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
}

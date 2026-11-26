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
/// Authenticates POST /api/v1/receivers/announce with a receiver credential only
/// (docs/contracts/receiver-discovery.md §3). Connector access tokens are not recognized here, and
/// <see cref="ConnectorAuthenticationFilter"/> never recognizes a receiver credential. The pushed
/// principal has no permissions and is not the desktop administrator.
/// </summary>
internal sealed class ReceiverCredentialAuthenticationFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers["X-Request-Id"] = ApiResults.RequestId(context);

        // Armed before anything can fail, so error responses carry it too.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";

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

            var credential = TransportGuards.RequireBearer(context);
            var discovery = context.RequestServices.GetRequiredService<IReceiverDiscoveryService>();
            var principal = await discovery.AuthenticateAsync(credential, context.RequestAborted);

            var accessor = context.RequestServices.GetRequiredService<IPrincipalAccessor>();
            using var scope = accessor.Push(principal);
            context.Items["harnesshub.principal"] = principal;

            return await next(invocation);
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
            // Never the credential or the body: only the request id and the failure type.
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("HarnessHub.Http");
            logger.LogError(
                "Unhandled announce failure {RequestId} {ErrorType}",
                ApiResults.RequestId(context),
                exception.GetType().Name);

            return ApiResults.FromError(
                context,
                new BusinessException(BusinessErrorCodes.InternalError, "An unexpected server error occurred."));
        }
    }
}

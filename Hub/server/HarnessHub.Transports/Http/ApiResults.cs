using System.Text.Json;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports.Http;

internal static class ApiResults
{
    public const string RequestIdItem = "harnesshub.request_id";

    /// <summary>Returns the request id, creating and persisting one when the outer middleware has not yet done so.</summary>
    public static string RequestId(HttpContext context)
    {
        if (context.Items.TryGetValue(RequestIdItem, out var value) && value is string text && text.Length > 0)
            return text;

        var created = "req-" + Guid.NewGuid().ToString("N");
        context.Items[RequestIdItem] = created;
        return created;
    }

    public static void SetResultCode(HttpContext context, string code) =>
        context.Items[RequestDiagnostics.ResultCodeItem] = code;

    public static IResult Data(HttpContext context, object data) =>
        Results.Json(
            new Dictionary<string, object?>
            {
                ["request_id"] = RequestId(context),
                ["data"] = data
            },
            HarnessJson.Options);

    public static IResult Command<T>(HttpContext context, CommandResult<T> result)
    {
        context.Response.Headers["X-Request-Id"] = result.RequestId;
        return Results.Json(result, HarnessJson.Options);
    }

    public static IResult FromError(HttpContext context, BusinessException exception)
    {
        SetResultCode(context, exception.Code);
        var status = BusinessErrorStatus.GetHttpStatus(exception.Code);
        if (status is 429 or 503)
        {
            context.Response.Headers.RetryAfter = "1";
        }

        return Results.Json(
            new
            {
                request_id = RequestId(context),
                error = new
                {
                    code = exception.Code,
                    message = exception.Message,
                    details = exception.Details,
                    retryable = exception.Retryable
                }
            },
            HarnessJson.Options,
            statusCode: status);
    }

    public static async Task<IResult> RunAsync(HttpContext context, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (BusinessException exception)
        {
            return FromError(context, exception);
        }
        catch (JsonException)
        {
            return FromError(
                context,
                new BusinessException(BusinessErrorCodes.ValidationError, "The request body is not valid contract JSON."));
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return FromError(context, RequestBodyLimit.Exceeded());
        }
        catch (BadHttpRequestException)
        {
            return FromError(
                context,
                new BusinessException(BusinessErrorCodes.ValidationError, "The request could not be read."));
        }
        catch (Exception exception)
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("HarnessHub.Http");
            logger.LogError(
                "Unhandled request failure {RequestId} {Path} {ErrorType}",
                RequestId(context),
                context.Request.Path.Value,
                exception.GetType().Name);

            return FromError(
                context,
                new BusinessException(BusinessErrorCodes.InternalError, "An unexpected server error occurred."));
        }
    }
}

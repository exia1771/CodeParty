using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Localization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Localization;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports.Http;

internal static class ApiResults
{
    public const string RequestIdItem = "harnesshub.request_id";

    internal static readonly IReadOnlyDictionary<Type, string[]> ReceiverDisplayMetadataFields = new Dictionary<Type, string[]>
    {
        [typeof(MetaEntriesView)] = ["receiver_display_metadata"],
        [typeof(ReceiverWorkItem)] = ["system_label", "system_detail"],
        [typeof(InteractionApprovalOption)] = ["description_key", "description_detail"],
        [typeof(InteractionAction)] = ["title_harness", "summary_key", "approval_body"],
        [typeof(ReceiverBackgroundTask)] = ["title_key", "latest_activity_key", "result_key"],
        [typeof(ReceiverQuotaMeter)] = ["label_key", "label_subject"]
    };

    internal static readonly IReadOnlyDictionary<Type, string[]> KeyVaultWebsiteAccountFields = new Dictionary<Type, string[]>
    {
        [typeof(KeyVaultCatalogView)] = ["website_domains"],
        [typeof(KeyVaultFriendCatalogView)] = ["website_domains"],
        [typeof(KeyVaultEntryView)] = ["category", "site_domain", "site_origin", "username_hint", "last_used_at"],
        [typeof(KeyVaultGrantView)] = ["site_origin"],
        [typeof(KeyVaultUsageRecordView)] = ["category", "site_domain", "site_origin"],
        [typeof(KeyVaultAccessLogView)] = ["category", "site_domain_snapshot", "site_origin_snapshot"]
    };

    internal static readonly IReadOnlyDictionary<Type, string[]> KeyVaultDeviceBindingFields = new Dictionary<Type, string[]>
    {
        [typeof(ConnectorView)] = ["receiver_installation_id"],
        [typeof(KeyVaultGrantView)] = ["device_bindings"],
        [typeof(KeyVaultUsageRecordView)] = ["device_connector_id", "device_installation_id", "device_display_name"],
        [typeof(KeyVaultAccessLogView)] = ["device_connector_id", "device_installation_id", "device_display_name"]
    };

    internal static readonly IReadOnlyDictionary<Type, string[]> BrowserInteractiveFields = new Dictionary<Type, string[]>
    {
        [typeof(ReceiverWorkspaceIntentView)] = ["browser_sites"]
    };

    internal static readonly IReadOnlyDictionary<Type, string[]> BuiltinExtensionFields = new Dictionary<Type, string[]>
    {
        [typeof(MessageView)] = ["author_kind"]
    };

    internal static readonly IReadOnlyDictionary<Type, string[]> ReceiverTurnProgressFields = new Dictionary<Type, string[]>
    {
        [typeof(MetaEntriesView)] = ["receiver_turn_progress"],
        [typeof(ReceiverActiveTurn)] = ["native_progress_at"]
    };

    private static readonly ConcurrentDictionary<(bool DisplayMetadata, bool WebsiteAccounts, bool DeviceBindings, bool BrowserInteractive, bool BuiltinExtensions, bool TurnProgress), JsonSerializerOptions> ApiJsonOptionsCache = new();

    internal static void OmitFields(JsonTypeInfo info, IReadOnlyDictionary<Type, string[]> fieldsByType)
    {
        if (!fieldsByType.TryGetValue(info.Type, out var fields)) return;
        for (var index = info.Properties.Count - 1; index >= 0; index--)
        {
            if (fields.Contains(info.Properties[index].Name, StringComparer.Ordinal)) info.Properties.RemoveAt(index);
        }
    }

    internal static void OmitReceiverDisplayMetadata(JsonTypeInfo info) =>
        OmitFields(info, ReceiverDisplayMetadataFields);

    internal static void OmitKeyVaultWebsiteAccounts(JsonTypeInfo info) =>
        OmitFields(info, KeyVaultWebsiteAccountFields);

    internal static void OmitKeyVaultDeviceBindings(JsonTypeInfo info) =>
        OmitFields(info, KeyVaultDeviceBindingFields);

    internal static void OmitBrowserInteractiveFields(JsonTypeInfo info) =>
        OmitFields(info, BrowserInteractiveFields);

    internal static void OmitBuiltinExtensions(JsonTypeInfo info) =>
        OmitFields(info, BuiltinExtensionFields);

    internal static void OmitReceiverTurnProgress(JsonTypeInfo info) =>
        OmitFields(info, ReceiverTurnProgressFields);

    internal static JsonSerializerOptions ApiJsonOptions(HttpContext context)
    {
        var displayMetadata = context.Request.Headers[DesktopProtocol.ReceiverDisplayMetadataHeader] == DesktopProtocol.Version;
        var websiteAccounts = context.Request.Headers[DesktopProtocol.KeyVaultWebsiteAccountsHeader] == DesktopProtocol.Version;
        var deviceBindings = context.Request.Headers[DesktopProtocol.KeyVaultDeviceBindingsHeader] == DesktopProtocol.Version;
        var browserInteractive = context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] == DesktopProtocol.Version;
        var builtinExtensions = context.Request.Headers[DesktopProtocol.BuiltinExtensionMentionsHeader] == DesktopProtocol.Version;
        var turnProgress = context.Request.Headers[DesktopProtocol.ReceiverTurnProgressHeader] == DesktopProtocol.Version;
        if (displayMetadata && websiteAccounts && deviceBindings && browserInteractive && builtinExtensions && turnProgress) return HarnessJson.Options;
        return ApiJsonOptionsCache.GetOrAdd((displayMetadata, websiteAccounts, deviceBindings, browserInteractive, builtinExtensions, turnProgress), static key => new JsonSerializerOptions(HarnessJson.Options)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        if (!key.DisplayMetadata) OmitReceiverDisplayMetadata(info);
                        if (!key.WebsiteAccounts) OmitKeyVaultWebsiteAccounts(info);
                        if (!key.DeviceBindings) OmitKeyVaultDeviceBindings(info);
                        if (!key.BrowserInteractive) OmitBrowserInteractiveFields(info);
                        if (!key.BuiltinExtensions) OmitBuiltinExtensions(info);
                        if (!key.TurnProgress) OmitReceiverTurnProgress(info);
                    }
                }
            }
        });
    }

    private static string? ResolveLanguage(HttpContext context) =>
        RequestLanguageContext.Current ?? HarnessLanguage.ParseAcceptLanguage(context.Request.Headers.AcceptLanguage.ToString());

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
            ApiJsonOptions(context));

    public static IResult Command<T>(HttpContext context, CommandResult<T> result)
    {
        context.Response.Headers["X-Request-Id"] = result.RequestId;
        return Results.Json(result, ApiJsonOptions(context));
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
                    message = ServerText.LocalizeError(exception.Message, ResolveLanguage(context)),
                    details = exception.Details,
                    retryable = exception.Retryable
                }
            },
            HarnessJson.Options,
            statusCode: status);
    }

    public static async Task<IResult> RunAsync(HttpContext context, Func<Task<IResult>> action)
    {
        using var languageScope = RequestLanguageContext.BeginScope(ResolveLanguage(context));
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

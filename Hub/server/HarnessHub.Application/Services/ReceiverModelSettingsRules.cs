using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverModelSettingsRules
{
    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
        { "pending", "deferred", "applying", "applied", "failed" };
    private static readonly HashSet<string> Errors = new(StringComparer.Ordinal)
        { "unsupported", "native_rejected", "unconfirmed", "catalog_changed", "unavailable" };

    internal static ReceiverModelCatalog ValidateCatalog(ReceiverModelCatalog catalog)
    {
        if (catalog?.Models is null || catalog.Models.Count > 32)
            throw Fail.Validation("A catalog with at most 32 models is required.", "catalog");
        if (catalog.SpeedBilling is not (null or "chatgpt" or "api"))
            throw Fail.Validation("The speed billing source must be chatgpt or api.", "catalog.speed_billing");
        ValidateNativeDefault(catalog.NativeDefault, "catalog.native_default");
        var ids = new HashSet<(string?, string)>();
        foreach (var model in catalog.Models)
        {
            if (model is null) throw Fail.Validation("Invalid model catalog entry.", "catalog");
            Text(model.ModelId, "model_id", 512, false);
            if (model.Provider is not null) Text(model.Provider, "provider", MaxProvider, false);
            if (!ids.Add((model.Provider, model.ModelId)) || model.ReasoningEfforts is null || model.ReasoningEfforts.Count > 16)
                throw Fail.Validation("Catalog (provider, model_id) pairs must be unique and have at most 16 efforts.", "catalog");
            var efforts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var effort in model.ReasoningEfforts)
            {
                Text(effort, "reasoning_efforts", 64, true);
                if (!efforts.Add(effort)) throw Fail.Validation("Catalog effort values must be unique.", "catalog");
            }
            if (model.ServiceTiers is { } tiers && (tiers.Count is < 1 or > 2 ||
                tiers.Any(tier => tier is not (ModelServiceTiers.Fast or ModelServiceTiers.Ultrafast)) ||
                tiers.Distinct(StringComparer.Ordinal).Count() != tiers.Count))
                throw Fail.Validation("The additional service tiers must be distinct Fast or Ultrafast entries.", "catalog.service_tiers");
            if (model.DefaultServiceTier is { } defaultTier && !SupportsServiceTier(model, defaultTier))
                throw Fail.Validation("The default service tier must be available for this model.", "catalog.default_service_tier");
        }
        var canonical = catalog with { Models = Ordered(catalog.Models)
            .Select(model => model with
            {
                ReasoningEfforts = model.ReasoningEfforts.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                ServiceTiers = model.ServiceTiers?.OrderBy(value => value, StringComparer.Ordinal).ToArray()
            }).ToArray() };
        if (!string.Equals(catalog.Version, CatalogHash(canonical), StringComparison.Ordinal))
            throw Fail.Validation("The catalog version does not match its canonical content.", "catalog.version");
        return canonical;
    }

    internal static void ValidateNativeDefault(ReceiverNativeModelDefault? nativeDefault, string field)
    {
        if (nativeDefault is not { } native) return;
        Text(native.ModelId, $"{field}.model_id", 512, false);
        if (native.Provider is not null) Text(native.Provider, $"{field}.provider", MaxProvider, false);
        if (native.ReasoningEffort is not null) Text(native.ReasoningEffort, $"{field}.reasoning_effort", 64, true);
    }

    /// <summary>Provider-less entries first (as before providers existed), then by provider and model_id, all ordinal.</summary>
    private static IEnumerable<ReceiverModelOption> Ordered(IEnumerable<ReceiverModelOption> models) =>
        models.OrderBy(model => model.Provider is null ? 0 : 1).ThenBy(model => model.Provider ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(model => model.ModelId, StringComparer.Ordinal);

    /// <summary>
    /// v1 for catalogs without any provider (byte-identical to receivers that predate providers); v2 as soon as one entry
    /// has a provider. v3 adds speed billing and the supported/default tiers, and always includes provider parts.
    /// </summary>
    internal static string CatalogHash(ReceiverModelCatalog catalog)
    {
        var withSpeeds = HasSpeedMetadata(catalog);
        var withProviders = withSpeeds || catalog.Models.Any(model => model.Provider is not null);
        var text = new StringBuilder(withSpeeds ? "receiver-model-settings-v3\n"
            : withProviders ? "receiver-model-settings-v2\n" : "receiver-model-settings-v1\n");
        if (withSpeeds) Part(catalog.SpeedBilling ?? string.Empty);
        Count(catalog.Models.Count);
        foreach (var model in Ordered(catalog.Models))
        {
            if (withProviders) Part(model.Provider ?? string.Empty);
            Part(model.ModelId);
            Count(model.ReasoningEfforts.Count);
            foreach (var effort in model.ReasoningEfforts.OrderBy(value => value, StringComparer.Ordinal)) Part(effort);
            if (withSpeeds)
            {
                var tiers = model.ServiceTiers ?? [];
                Count(tiers.Count);
                foreach (var tier in tiers.OrderBy(value => value, StringComparer.Ordinal)) Part(tier);
                Part(model.DefaultServiceTier ?? string.Empty);
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

        void Count(int value) => text.Append(value.ToString(CultureInfo.InvariantCulture)).Append(':');
        void Part(string value)
        {
            Count(Encoding.UTF8.GetByteCount(value));
            text.Append(value);
        }
    }

    internal static bool HasSpeedMetadata(ReceiverModelCatalog catalog) => catalog.SpeedBilling is not null ||
        catalog.Models.Any(model => model.ServiceTiers is not null || model.DefaultServiceTier is not null);

    internal static bool SupportsServiceTier(ReceiverModelCatalog? catalog, string? provider, string modelId, string tier) =>
        catalog?.Models.SingleOrDefault(model => model.ModelId == modelId && model.Provider == provider) is { } model &&
        SupportsServiceTier(model, tier);

    private static bool SupportsServiceTier(ReceiverModelOption model, string tier) =>
        model.ServiceTiers is { Count: > 0 } tiers && (tier == ModelServiceTiers.Standard || tiers.Contains(tier, StringComparer.Ordinal));

    internal static void Text(string? value, string field, int maximum, bool allowEmpty)
    {
        if (value is null || value.Length > maximum || (!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Any(char.IsControl))
            throw Fail.Validation("The setting must be bounded Unicode text without control characters.", field);
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                    throw Fail.Validation("The setting must contain valid Unicode.", field);
            }
            else if (char.IsLowSurrogate(value[index])) throw Fail.Validation("The setting must contain valid Unicode.", field);
        }
    }

    internal const int MaxProvider = 128;

    internal static bool Contains(ReceiverModelCatalog catalog, string? provider, string modelId, string? effort)
    {
        var model = catalog.Models.SingleOrDefault(item => item.ModelId == modelId && string.Equals(item.Provider, provider, StringComparison.Ordinal));
        return model is not null && (model.ReasoningEfforts.Count == 0
            ? effort is null : effort is not null && model.ReasoningEfforts.Contains(effort, StringComparer.Ordinal));
    }

    internal static void ValidateSelection(ReceiverModelCatalog catalog, string? provider, string modelId, string? effort)
    {
        Text(modelId, "model_id", 512, false);
        if (provider is not null) Text(provider, "provider", MaxProvider, false);
        if (effort is not null) Text(effort, "reasoning_effort", 64, true);
        if (!Contains(catalog, provider, modelId, effort))
            throw Fail.Validation("The selected provider, model and effort are not in the current catalog.", "model_id");
    }

    internal static void ValidateReceipt(ReceiverModelReceipt receipt, ReceiverModelSelection? desired, ReceiverModelCatalog catalog)
    {
        if (desired is null || receipt.Revision != desired.Revision || receipt.ModelId != desired.ModelId || receipt.ReasoningEffort != desired.ReasoningEffort
            || !string.Equals(receipt.Provider, desired.Provider, StringComparison.Ordinal))
            throw Fail.Validation("The receipt must match the current requested model settings.", "receipt");
        if (!States.Contains(receipt.State) || receipt.PendingRoutes is < 0 or > 10000 || receipt.AppliedRoutes is < 0 or > 10000)
            throw Fail.Validation("The receipt state or route counts are invalid.", "receipt");
        if (receipt.State == "failed" ? !Errors.Contains(receipt.ErrorCode ?? "") : receipt.ErrorCode is not null)
            throw Fail.Validation("Only a failed receipt may contain a fixed error code.", "receipt.error_code");
        if (receipt.State == "applied" && (receipt.AppliedRoutes == 0 || receipt.PendingRoutes != 0 || !Contains(catalog, desired.Provider, desired.ModelId, desired.ReasoningEffort)))
            throw Fail.Validation("Applied requires at least one confirmed route, no pending routes and an available selection.", "receipt");
    }

    internal static Connector RequireActiveConnector(IDataSession session, Guid connectorId)
    {
        var connector = session.Query<Connector>().SingleOrDefault(item => item.Id == connectorId) ?? throw Fail.NotFound("Connector");
        var agent = session.Query<Agent>().SingleOrDefault(item => item.Id == connector.AgentId);
        if (!connector.IsActive || agent is null || agent.Archived)
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The connector or friend is no longer active.");
        return connector;
    }

    internal static Guid RequireReceiver(IDataSession session, ExecutionPrincipal principal, DateTimeOffset now)
    {
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Model settings synchronization requires an authenticated connector.");
        var token = session.Query<AccessToken>().SingleOrDefault(item => item.Id == tokenId);
        if (token is null || token.ConnectorId != connectorId || !token.IsUsable(now))
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The connector credential is revoked or expired.");
        var connector = RequireActiveConnector(session, connectorId);
        if (connector.AgentId != principal.AgentId) throw Fail.Forbidden("The connector identity is no longer current.");
        return connectorId;
    }

    internal static bool IsOnline(IDataSession session, ReceiverModelSettings? settings, DateTimeOffset now)
    {
        if (settings is null) return false;
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == settings.ConnectorId);
        var token = session.QueryNoTracking<AccessToken>().SingleOrDefault(item => item.Id == settings.AccessTokenId);
        return token?.IsUsable(now) == true && lease?.IsHeldBy(settings.ReceiverInstanceId, now) == true && lease.InstallationId == settings.InstallationId;
    }

    internal static ReceiverModelSettingsView View(IDataSession session, Guid connectorId, ReceiverModelSettings? settings, DateTimeOffset now, bool desktop = false)
    {
        var online = IsOnline(session, settings, now);
        // An instance replacement invalidates its predecessor's receipt immediately,
        // even before the replacement has performed its first settings sync.
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        var currentIdentity = settings is not null && lease?.ReceiverInstanceId == settings.ReceiverInstanceId && lease.InstallationId == settings.InstallationId;
        return new ReceiverModelSettingsView { ConnectorId = connectorId, ReceiverInstanceId = settings?.ReceiverInstanceId,
            Catalog = Read<ReceiverModelCatalog>(settings?.CatalogJson), Revision = settings?.Revision ?? 0,
            Desired = Read<ReceiverModelSelection>(settings?.DesiredJson),
            NewConversationServiceTier = desktop ? settings?.NewConversationServiceTier : null,
            NewConversationServiceTierRevision = desktop && currentIdentity && settings!.SupportsServiceTiers
                ? settings.NewConversationServiceTierRevision : null,
            Receipt = currentIdentity ? Read<ReceiverModelReceipt>(settings?.ReceiptJson) : null, Online = online };
    }

    internal static T? Read<T>(string? json) where T : class => json is null ? null : JsonSerializer.Deserialize<T>(json, HarnessJson.Options);
    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, HarnessJson.Options);
}

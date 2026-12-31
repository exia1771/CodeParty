namespace HarnessHub.Domain;

/// <summary>Connector-wide model intent, advertised catalog and current-instance acknowledgement.</summary>
public sealed class ReceiverModelSettings
{
    private ReceiverModelSettings() { }

    public Guid ConnectorId { get; private set; }
    public Guid InstallationId { get; private set; }
    public Guid ReceiverInstanceId { get; private set; }
    public Guid AccessTokenId { get; private set; }
    public string CatalogVersion { get; private set; } = string.Empty;
    public string CatalogJson { get; private set; } = string.Empty;
    public long Revision { get; private set; }
    public string? DesiredJson { get; private set; }
    public string? ReceiptJson { get; private set; }
    public bool SupportsServiceTiers { get; private set; }
    public string? NewConversationServiceTier { get; private set; }
    public long NewConversationServiceTierRevision { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>receiver-route-model-settings.md §3: the instance that declared supports_route_overrides on its latest sync.</summary>
    public Guid? RouteOverridesInstanceId { get; private set; }

    public bool SupportsRouteOverrides => RouteOverridesInstanceId is { } declared && declared == ReceiverInstanceId;

    public void DeclareRouteOverrides(bool supported, bool supportsServiceTiers)
    {
        RouteOverridesInstanceId = supported ? ReceiverInstanceId : null;
        SupportsServiceTiers = supported && supportsServiceTiers;
    }

    // This default is consumed only at conversation creation. Existing intents and receipts stay valid.
    public void SetNewConversationServiceTier(string? tier, DateTimeOffset now)
    {
        NewConversationServiceTierRevision = checked(NewConversationServiceTierRevision + 1);
        NewConversationServiceTier = tier;
        UpdatedAt = now;
    }

    public static ReceiverModelSettings Create(Guid connectorId) => new() { ConnectorId = connectorId };

    public void Observe(Guid installationId, Guid receiverInstanceId, Guid accessTokenId,
        string catalogVersion, string catalogJson, DateTimeOffset now)
    {
        if (InstallationId != installationId || ReceiverInstanceId != receiverInstanceId || CatalogVersion != catalogVersion)
            ReceiptJson = null;
        InstallationId = installationId;
        ReceiverInstanceId = receiverInstanceId;
        AccessTokenId = accessTokenId;
        CatalogVersion = catalogVersion;
        CatalogJson = catalogJson;
        UpdatedAt = now;
    }

    public void Request(long revision, string desiredJson, DateTimeOffset now)
    {
        Revision = revision;
        DesiredJson = desiredJson;
        ReceiptJson = null;
        UpdatedAt = now;
    }

    public void Acknowledge(string receiptJson, DateTimeOffset now)
    {
        ReceiptJson = receiptJson;
        UpdatedAt = now;
    }
}

namespace HarnessHub.Domain;

/// <summary>Receiver-owned extension metadata; never holds definitions or secrets.</summary>
public sealed class ReceiverExtensionCatalogState
{
    private ReceiverExtensionCatalogState() { }

    public Guid ConnectorId { get; private set; }
    public Guid InstallationId { get; private set; }
    public Guid ReceiverInstanceId { get; private set; }
    public Guid AccessTokenId { get; private set; }
    public string CatalogVersion { get; private set; } = string.Empty;
    public string CatalogJson { get; private set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Advertised by the receiver: it consumes Skill add requests and reports results.</summary>
    public bool SkillRequestsSupported { get; private set; }

    public static ReceiverExtensionCatalogState Create(Guid connectorId) => new() { ConnectorId = connectorId };

    public void Observe(Guid installationId, Guid receiverInstanceId, Guid accessTokenId,
        string catalogVersion, string catalogJson, bool skillRequestsSupported, DateTimeOffset now)
    {
        InstallationId = installationId;
        ReceiverInstanceId = receiverInstanceId;
        AccessTokenId = accessTokenId;
        CatalogVersion = catalogVersion;
        CatalogJson = catalogJson;
        SkillRequestsSupported = skillRequestsSupported;
        UpdatedAt = now;
    }
}

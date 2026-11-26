namespace HarnessHub.Domain;

/// <summary>One tenant-wide pointer is the only source of truth for the active provider.</summary>
public sealed class DecisionTenantSettings
{
    private DecisionTenantSettings() { }
    public int Id { get; private set; }
    public int CatalogVersion { get; private set; }
    public Guid? ActiveProviderId { get; private set; }
    public int ProxyVersion { get; private set; }
    public string ProxyMode { get; private set; } = "direct";
    public string? ProxyAddress { get; private set; }

    public static DecisionTenantSettings Create() => new() { Id = 1 };

    public void UpdateCatalog(Guid? activeProviderId)
    {
        ActiveProviderId = activeProviderId;
        CatalogVersion = checked(CatalogVersion + 1);
    }

    public void UpdateProxy(string mode, string? address)
    {
        ProxyMode = mode;
        ProxyAddress = address;
        ProxyVersion = checked(ProxyVersion + 1);
    }
}

public sealed class DecisionProviderRecord
{
    private DecisionProviderRecord() { }
    public Guid Id { get; private set; }
    public string Name { get; private set; } = "";
    public string TypeKey { get; private set; } = "";
    public string ValuesJson { get; private set; } = "{}";
    /// <summary>Per-field authenticated ciphertext only. No plaintext credentials are persisted.</summary>
    public string SecretsJson { get; private set; } = "{}";
    public string ProxyMode { get; private set; } = "inherit";
    public int TimeoutMs { get; private set; }

    public static DecisionProviderRecord Create(Guid id, string typeKey)
        => new() { Id = id, TypeKey = typeKey };

    public void Update(string name, string valuesJson, string secretsJson, string proxyMode, int timeoutMs)
    {
        Name = name;
        ValuesJson = valuesJson;
        SecretsJson = secretsJson;
        ProxyMode = proxyMode;
        TimeoutMs = timeoutMs;
    }
}

public sealed class DecisionPresetRecord
{
    private DecisionPresetRecord() { }
    public Guid Id { get; private set; }
    public Guid TeamId { get; private set; }
    public string Name { get; private set; } = "";
    public string NormalizedName { get; private set; } = "";
    public int Version { get; private set; }
    public string RulesJson { get; private set; } = "[]";

    public static DecisionPresetRecord Create(Guid id, Guid teamId)
        => new() { Id = id, TeamId = teamId };

    public void Update(string name, string normalizedName, string rulesJson)
    {
        Name = name;
        NormalizedName = normalizedName;
        RulesJson = rulesJson;
        Version = checked(Version + 1);
    }
}

public sealed class DecisionProjectRulesRecord
{
    private DecisionProjectRulesRecord() { }
    public Guid ProjectId { get; private set; }
    public int Version { get; private set; }
    public string RulesJson { get; private set; } = "[]";

    public static DecisionProjectRulesRecord Create(Guid projectId)
        => new() { ProjectId = projectId };

    public void Update(string rulesJson)
    {
        RulesJson = rulesJson;
        Version = checked(Version + 1);
    }
}

namespace HarnessHub.Domain;

/// <summary>A ready receiver's installation and directory profile, independent of conversation membership.</summary>
public sealed class ReceiverEndpoint
{
    private ReceiverEndpoint() { }

    public Guid ConnectorId { get; private set; }
    public Guid? InstallationId { get; private set; }
    public Guid? ReceiverInstanceId { get; private set; }
    public string? DisplayName { get; private set; }
    public string? DefaultWorkspace { get; private set; }
    public string? PathKind { get; private set; }
    public string? DeviceFingerprint { get; private set; }
    public List<string> BrowseRoots { get; private set; } = new();

    public static ReceiverEndpoint Create(Guid connectorId) => new() { ConnectorId = connectorId };

    public bool MatchesRegistration(Guid installationId, Guid instanceId, string name, string workspace, string pathKind,
        string? deviceFingerprint, IReadOnlyList<string> roots) =>
        InstallationId == installationId && ReceiverInstanceId == instanceId && DisplayName == name &&
        DefaultWorkspace == workspace && PathKind == pathKind && DeviceFingerprint == deviceFingerprint && BrowseRoots.SequenceEqual(roots);

    public bool Register(Guid installationId, Guid instanceId, string name, string workspace, string pathKind,
        string? deviceFingerprint, IReadOnlyList<string> roots)
    {
        if (InstallationId is { } bound && bound != installationId)
            throw new InvalidOperationException("A paired endpoint belongs to one installation.");
        if (MatchesRegistration(installationId, instanceId, name, workspace, pathKind, deviceFingerprint, roots))
            return false;
        InstallationId = installationId;
        ReceiverInstanceId = instanceId;
        DisplayName = name;
        DefaultWorkspace = workspace;
        PathKind = pathKind;
        DeviceFingerprint = deviceFingerprint;
        BrowseRoots = roots.ToList();
        return true;
    }
}

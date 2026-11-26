namespace HarnessHub.Domain;

/// <summary>A model override and its receiver receipt for one member in one conversation branch.</summary>
public sealed class BranchRouteModelSetting
{
    private BranchRouteModelSetting() { }

    public Guid ProjectId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public long Revision { get; private set; }
    public string? OverrideJson { get; private set; }
    public string? ReceiptJson { get; private set; }

    public static BranchRouteModelSetting Create(Guid projectId, Guid membershipId, Guid branchId, Guid connectorId) => new()
    {
        ProjectId = projectId, MembershipId = membershipId, BranchId = branchId, ConnectorId = connectorId
    };

    public void Request(string? overrideJson, string? receiptJson = null)
    {
        Revision = checked(Revision + 1);
        OverrideJson = overrideJson;
        ReceiptJson = receiptJson;
    }

    public void Rebind(Guid connectorId)
    {
        if (ConnectorId == connectorId) return;
        ConnectorId = connectorId;
        Revision = 0;
        OverrideJson = null;
        ReceiptJson = null;
    }

    public void Acknowledge(string receiptJson) => ReceiptJson = receiptJson;

    public void ClearReceipt() => ReceiptJson = null;
}

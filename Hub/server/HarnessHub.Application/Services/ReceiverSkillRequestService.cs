using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// The authenticated receiver side of Skill add requests: fetch pending requests for the current
/// receiver instance and report the local result. This is not a model tool and never writes files.
/// </summary>
public sealed class ReceiverSkillRequestService(
    IDataSessionFactory sessions,
    IPrincipalAccessor accessor,
    IClock clock) : IReceiverSkillRequestService
{
    public async Task<ReceiverSkillRequestsView> GetPendingAsync(Guid receiverInstanceId, CancellationToken cancellationToken = default)
    {
        if (receiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = RequireReceiver(session, receiverInstanceId, now);
        var rows = session.QueryNoTracking<ReceiverSkillRequest>()
            .Where(row => row.ConnectorId == connectorId && row.Status == ReceiverSkillRequestStatuses.Pending)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToList();
        return new ReceiverSkillRequestsView
        {
            ConnectorId = connectorId,
            Requests = rows.Select(View).ToArray()
        };
    }

    public async Task<ReceiverSkillRequestView> ReportAsync(ReceiverSkillRequestReport report, CancellationToken cancellationToken = default)
    {
        if (report is null) throw Fail.Validation("A report is required.");
        if (report.ReceiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        if (report.RequestId == Guid.Empty) throw Fail.Validation("A request id is required.", "request_id");
        if (report.Status is not (ReceiverSkillRequestStatuses.Saved or ReceiverSkillRequestStatuses.Failed or ReceiverSkillRequestStatuses.Unsupported))
            throw Fail.Validation("status must be saved, failed or unsupported.", "status");
        var error = report.Error?.Trim();
        if (error is { Length: > ReceiverSkillRequest.MaxErrorLength })
            throw Fail.Validation($"error must be at most {ReceiverSkillRequest.MaxErrorLength} characters.", "error");

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = RequireReceiver(session, report.ReceiverInstanceId, now);
        var row = session.Query<ReceiverSkillRequest>()
            .SingleOrDefault(item => item.Id == report.RequestId && item.ConnectorId == connectorId)
            ?? throw Fail.NotFound("Skill request");
        row.Report(report.Status, string.IsNullOrWhiteSpace(error) ? null : error, now);
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return View(row);
    }

    private Guid RequireReceiver(IDataSession session, Guid receiverInstanceId, DateTimeOffset now)
    {
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(receiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Skill requests require the current live receiver lease.");
        return connectorId;
    }

    private static ReceiverSkillRequestView View(ReceiverSkillRequest row) => new()
    {
        RequestId = row.Id,
        ConnectorId = row.ConnectorId,
        Path = row.Path,
        DisplayName = row.DisplayName,
        Description = row.Description,
        Status = row.Status,
        Error = row.Error,
        CreatedAt = row.CreatedAt,
        UpdatedAt = row.UpdatedAt
    };
}

using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    /// <summary>
    /// Queues a request for a receiver to add one local SKILL.md. The Hub cannot read or write the
    /// receiver filesystem, so this is a durable request, not an import: status always starts pending.
    /// </summary>
    public Task<CommandResult<ReceiverSkillRequestView>> AddReceiverSkillAsync(Guid connectorId,
        AddReceiverSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receiver_skills.add", null, options, new { connector_id = connectorId, command }, context =>
        {
            context.RequireAdmin();
            _ = ReceiverModelSettingsRules.RequireActiveConnector(context.Session, connectorId);
            var path = RequireSkillPath(command.Path);
            var name = SkillText(command.DisplayName, "display_name", ReceiverSkillRequest.MaxNameLength);
            var description = SkillText(command.Description, "description", ReceiverSkillRequest.MaxDescriptionLength);
            var row = ReceiverSkillRequest.Create(connectorId, path, name, description, context.Now);
            context.Session.Add(row);
            return Task.FromResult(View(row));
        }, cancellationToken: cancellationToken, authorize: context =>
        {
            context.RequireAdmin();
            _ = ReceiverModelSettingsRules.RequireActiveConnector(context.Session, connectorId);
            return Task.CompletedTask;
        });

    public async Task<ReceiverSkillRequestsView> GetReceiverSkillRequestsAsync(Guid connectorId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = ReceiverModelSettingsRules.RequireActiveConnector(session, connectorId);
        var rows = session.QueryNoTracking<ReceiverSkillRequest>()
            .Where(row => row.ConnectorId == connectorId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .ToList();
        return new ReceiverSkillRequestsView { ConnectorId = connectorId, Requests = rows.Select(View).ToArray() };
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

    private static string RequireSkillPath(string? path)
    {
        ReceiverModelSettingsRules.Text(path, "path", ReceiverSkillRequest.MaxPathLength, false);
        var value = path!.Trim();
        var absolute = value.StartsWith('/') || value.StartsWith("\\\\", StringComparison.Ordinal) ||
            (value.Length >= 4 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/');
        if (!absolute)
        {
            throw Fail.Validation("The SKILL.md path must be absolute on the receiver machine.", "path");
        }

        var separator = value.LastIndexOfAny(['/', '\\']);
        var fileName = separator >= 0 ? value[(separator + 1)..] : value;
        if (!string.Equals(fileName, "SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            throw Fail.Validation("The path must point at a file named SKILL.md.", "path");
        }

        return value;
    }

    private static string? SkillText(string? value, string field, int maximum)
    {
        if (value is null)
        {
            return null;
        }

        ReceiverModelSettingsRules.Text(value, field, maximum, true);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

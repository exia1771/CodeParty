using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverExtensionsRules
{
    private static readonly Regex Identifier = new("\\A[a-zA-Z0-9][a-zA-Z0-9._-]*\\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Errors = new(StringComparer.Ordinal)
        { "unsupported", "native_rejected", "unconfirmed", "catalog_changed", "unavailable" };

    internal static ReceiverExtensionCatalog ValidateCatalog(ReceiverExtensionCatalog catalog)
    {
        if (catalog?.Entries is null || catalog.Entries.Count > 128)
            throw Fail.Validation("An extension catalog with at most 128 entries is required.", "catalog");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in catalog.Entries)
        {
            if (entry is null) throw Fail.Validation("Invalid extension catalog entry.", "catalog");
            ValidateId(entry.ExtensionId);
            if (entry.DefinitionVersion is not { Length: 64 } || entry.DefinitionVersion.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
                throw Fail.Validation("A definition version must be a lowercase SHA256 digest.", "catalog.entries.definition_version");
            if (!ids.Add(entry.ExtensionId)) throw Fail.Validation("Extension IDs must be unique.", "catalog.entries");
            if (entry.Kind is not ("mcp" or "skill")) throw Fail.Validation("Extension kind must be mcp or skill.", "catalog.entries.kind");
            ReceiverModelSettingsRules.Text(entry.DisplayName, "catalog.entries.display_name", 200, false);
            if (entry.Description is not null) ReceiverModelSettingsRules.Text(entry.Description, "catalog.entries.description", 1000, true);
        }
        var normalized = catalog with { Entries = catalog.Entries.OrderBy(entry => entry.ExtensionId, StringComparer.Ordinal).ToArray() };
        if (!string.Equals(catalog.Version, CatalogHash(normalized), StringComparison.Ordinal))
            throw Fail.Validation("The catalog version does not match its canonical content.", "catalog.version");
        return normalized;
    }

    internal static string CatalogHash(ReceiverExtensionCatalog catalog)
    {
        var text = new StringBuilder("receiver-extensions-v1\n").Append(catalog.ExclusiveSelection ? '1' : '0').Append(':')
            .Append(catalog.Entries.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var entry in catalog.Entries.OrderBy(entry => entry.ExtensionId, StringComparer.Ordinal))
        {
            Part(entry.ExtensionId); Part(entry.Kind); Part(entry.DefinitionVersion); Part(entry.DisplayName); Part(entry.Description ?? "");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    internal static string[] ValidateIds(IReadOnlyList<string>? ids)
    {
        if (ids is null || ids.Count > 128) throw Fail.Validation("A complete selection of at most 128 extension IDs is required.", "extension_ids");
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            ValidateId(id);
            if (!distinct.Add(id)) throw Fail.Validation("Extension IDs must be unique.", "extension_ids");
        }
        return distinct.OrderBy(id => id, StringComparer.Ordinal).ToArray();
    }

    private static void ValidateId(string? id)
    {
        if (id is null || id.Length is < 1 or > 128 || !Identifier.IsMatch(id) ||
            string.Equals(id, "harnesshub", StringComparison.OrdinalIgnoreCase) || string.Equals(id, "hub", StringComparison.OrdinalIgnoreCase))
            throw Fail.Validation("An extension ID must be a bounded identifier and cannot replace the Hub connection.", "extension_id");
    }

    internal static ReceiverExtensionSelection? Selection(ProjectMember member) => ReceiverModelSettingsRules.Read<ReceiverExtensionSelection>(member.ExtensionSelectionJson);

    internal static bool IsOnline(IDataSession session, ReceiverExtensionCatalogState? row, DateTimeOffset now)
    {
        if (row is null) return false;
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == row.ConnectorId);
        var token = session.QueryNoTracking<AccessToken>().SingleOrDefault(item => item.Id == row.AccessTokenId);
        return token?.IsUsable(now) == true && lease?.IsHeldBy(row.ReceiverInstanceId, now) == true && lease.InstallationId == row.InstallationId;
    }

    internal static ReceiverExtensionsView View(IDataSession session, Guid connectorId, ReceiverExtensionCatalogState? row, DateTimeOffset now) =>
        new() { ConnectorId = connectorId, ReceiverInstanceId = row?.ReceiverInstanceId,
            Catalog = ReceiverModelSettingsRules.Read<ReceiverExtensionCatalog>(row?.CatalogJson), Online = IsOnline(session, row, now),
            SkillRequestsSupported = row?.SkillRequestsSupported == true };

    internal static void ValidateReceipt(CommandContext context, ProjectMember member, ReceiverReportCommand incoming)
    {
        var session = context.Session;
        var workspace = incoming.Workspace!;
        var receiverInstanceId = incoming.ReceiverInstanceId;
        var desired = Selection(member);
        var receipt = workspace.Extensions;
        var stored = WorkspaceBindings.Receipt(member);
        if (workspace.State == "ready" && stored is { State: "failed" } && stored.Generation == workspace.Generation && stored.RequestId == workspace.RequestId &&
            (desired is not null || stored.Extensions is not null))
            throw Fail.Validation("A failed managed native context requires an explicit new session.", "workspace.extensions");
        if (receipt is null)
        {
            if (desired is not null && workspace.State == "ready")
                throw Fail.Validation("A managed session requires a matching native extension receipt.", "workspace.extensions");
            return;
        }
        if (receipt.CatalogVersion is not { Length: 64 } || receipt.CatalogVersion.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw Fail.Validation("A receipt catalog version must be a lowercase SHA256 digest.", "workspace.extensions.catalog_version");
        var ids = ValidateIds(receipt.ExtensionIds);
        if (desired is not null && (receipt.CatalogVersion != desired.CatalogVersion || !ids.SequenceEqual(desired.ExtensionIds.OrderBy(id => id, StringComparer.Ordinal))))
            throw Fail.Validation("The native extension receipt must match the complete requested selection.", "workspace.extensions");
        if (receipt.State == "failed")
        {
            if (workspace.State != "failed" || !Errors.Contains(receipt.ErrorCode ?? ""))
                throw Fail.Validation("A failed extension receipt requires a failed session and a fixed error code.", "workspace.extensions");
            return;
        }
        if (receipt.State != "applied" || workspace.State != "ready" || receipt.ErrorCode is not null)
            throw Fail.Validation("Only a ready session can confirm applied extensions without an error.", "workspace.extensions");
        if (desired is null && ids.Length != 0)
            throw Fail.Validation("An unconfigured session may only confirm the default empty extension selection.", "workspace.extensions");
        var row = session.Query<ReceiverExtensionCatalogState>().SingleOrDefault(item => item.ConnectorId == member.ParticipationConnectorId);
        var catalog = ReceiverModelSettingsRules.Read<ReceiverExtensionCatalog>(row?.CatalogJson);
        var definitions = desired?.DefinitionVersions;
        var currentDefinitionsMatch = desired is null
            ? ids.Length == 0
            : definitions is null
                ? row?.CatalogVersion == receipt.CatalogVersion
                : definitions.Count == ids.Length && ids.All(id => definitions.TryGetValue(id, out var expected) &&
                    catalog?.Entries.Any(entry => entry.ExtensionId == id && entry.DefinitionVersion == expected) == true);
        if (row is null || row.ReceiverInstanceId != receiverInstanceId || catalog?.ExclusiveSelection != true ||
            !currentDefinitionsMatch || ids.Any(id => !catalog.Entries.Any(entry => entry.ExtensionId == id)) ||
            !SharedMcpRules.IsCurrentSelection(session, member.ParticipationConnectorId!.Value, ids, catalog))
        {
            if (ContinuesAcceptedTurn(context, member, incoming, stored)) return;
            throw Fail.Validation("The extension catalog or native receiver confirmation is no longer current.", "workspace.extensions");
        }
    }

    /// <summary>Definition edits fence new inputs, not heartbeats of a turn already accepted under the old snapshot.</summary>
    private static bool ContinuesAcceptedTurn(CommandContext context, ProjectMember member, ReceiverReportCommand incoming, ReceiverWorkspaceReport? stored)
    {
        if (incoming.ActiveTurn is not { } active || incoming.Session != ReceiverSessionStates.Ready ||
            incoming.Activity is not (ReceiverActivities.Responding or ReceiverActivities.WaitingUser) || incoming.Queue is not { InFlight: > 0 } ||
            !SameReadySnapshot(stored, incoming.Workspace)) return false;
        var session = context.Session;
        var report = session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == member.ParticipationConnectorId);
        if (report is null || report.StoppedAt is not null || report.AgentId != member.AgentId || report.ConnectorId != member.ParticipationConnectorId ||
            report.ReceiverInstanceId != incoming.ReceiverInstanceId || report.InstallationId != incoming.InstallationId || report.InstanceStartedAt != incoming.InstanceStartedAt ||
            lease?.IsHeldBy(incoming.ReceiverInstanceId, context.Now) != true || lease.InstallationId != incoming.InstallationId) return false;
        var previous = ReceiverTurnControls.Read(report);
        if (previous?.ActiveTurn is not { } prior || previous.Session != ReceiverSessionStates.Ready ||
            previous.Activity is not (ReceiverActivities.Responding or ReceiverActivities.WaitingUser) || previous.Queue.InFlight < 1 ||
            active.ExecutionId != prior.ExecutionId || active.ActionId != prior.ActionId || active.StartedAt != prior.StartedAt ||
            !SameReadySnapshot(previous.Workspace, incoming.Workspace)) return false;
        return !session.Query<ReceiverTurnStop>().Any(stop => stop.ProjectId == member.ProjectId && stop.MembershipId == member.MembershipId &&
            stop.ConnectorId == member.ParticipationConnectorId && stop.ReceiverInstanceId == incoming.ReceiverInstanceId && stop.Generation == member.SessionGeneration &&
            stop.ExecutionId == active.ExecutionId && stop.ActionId == active.ActionId && (stop.State == "interrupted" || stop.State == "already_finished"));
    }

    private static bool SameReadySnapshot(ReceiverWorkspaceReport? previous, ReceiverWorkspaceReport? incoming) =>
        previous is { State: "ready", Extensions: { State: "applied", ErrorCode: null } oldExtensions } &&
        incoming is { State: "ready", Extensions: { State: "applied", ErrorCode: null } extensions } &&
        previous.Generation == incoming.Generation && previous.RequestId == incoming.RequestId && previous.ErrorCode is null && incoming.ErrorCode is null &&
        previous.ActualPath == incoming.ActualPath && previous.HostName == incoming.HostName && previous.PathKind == incoming.PathKind && previous.WslDistro == incoming.WslDistro &&
        oldExtensions.CatalogVersion == extensions.CatalogVersion &&
        oldExtensions.ExtensionIds.Order(StringComparer.Ordinal).SequenceEqual(extensions.ExtensionIds.Order(StringComparer.Ordinal));
}

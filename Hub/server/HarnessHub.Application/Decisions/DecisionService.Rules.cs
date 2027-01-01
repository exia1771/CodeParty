using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using System.Text.Json;

namespace HarnessHub.Application.Decisions;

public sealed partial class DecisionService
{
    private const int MaxTeamPresets = 128;

    public async Task<DecisionPresetCatalogView> GetPresetsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireAdministrator();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireTeam(session, teamId);
        var scope = ResolveCandidates(session, teamId, null, null);
        return PresetCatalog(teamId, scope, session.QueryNoTracking<DecisionPresetRecord>()
            .Where(row => row.TeamId == teamId).ToList());
    }

    public async Task<DecisionPresetView> GetPresetAsync(Guid teamId, Guid presetId, CancellationToken cancellationToken = default)
    {
        RequireAdministrator();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireTeam(session, teamId);
        var record = session.QueryNoTracking<DecisionPresetRecord>().SingleOrDefault(row => row.TeamId == teamId && row.Id == presetId)
            ?? throw Fail.NotFound("Decision preset");
        return PresetView(record, ResolveCandidates(session, teamId, null, null));
    }

    public Task<CommandResult<DecisionPresetView>> SavePresetAsync(Guid teamId, SaveDecisionPresetCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.presets.save", null, options, new { team_id = teamId, command }, context =>
        {
            RequireTeam(context.Session, teamId);
            var records = context.Session.Query<DecisionPresetRecord>().Where(row => row.TeamId == teamId).ToList();
            var existing = command.PresetId is { } id
                ? records.SingleOrDefault(row => row.Id == id) ?? throw Fail.NotFound("Decision preset")
                : null;
            RequireVersion(command.ExpectedVersion, existing?.Version ?? 0);
            if (existing is null && records.Count >= MaxTeamPresets)
                throw Fail.Validation("Too many Decision presets.", "preset_id");
            var name = RequiredText(command.Name, "name", 100);
            if (records.Any(row => row.Id != existing?.Id && (row.NormalizedName == name.ToUpperInvariant() ||
                string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))))
                throw Fail.Validation("A Decision preset with that name already exists.", "name");
            var scope = ResolveCandidates(context.Session, teamId, null, null);
            var rules = ValidateRuleEdits(command.Rules, ReadRules(existing?.RulesJson), scope);
            var record = existing ?? DecisionPresetRecord.Create(Guid.NewGuid(), teamId);
            record.Update(name, name.ToUpperInvariant(), SerializeRules(rules));
            if (existing is null) context.Session.Add(record);
            return PresetView(record, scope);
        }, cancellationToken);

    public Task<CommandResult<DecisionPresetCatalogView>> DeletePresetAsync(Guid teamId, Guid presetId,
        DeleteDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.presets.delete", null, options, new { team_id = teamId, preset_id = presetId, command }, context =>
        {
            RequireTeam(context.Session, teamId);
            var records = context.Session.Query<DecisionPresetRecord>().Where(row => row.TeamId == teamId).ToList();
            var record = records.SingleOrDefault(row => row.Id == presetId) ?? throw Fail.NotFound("Decision preset");
            RequireVersion(command.ExpectedVersion, record.Version);
            if (!DecisionClientCapabilityContext.SupportsRuleMultiTargets)
                RequireMultiTargetSupport(ReadRules(record.RulesJson));
            context.Session.Remove(record);
            records.Remove(record);
            return PresetCatalog(teamId, ResolveCandidates(context.Session, teamId, null, null), records);
        }, cancellationToken);

    public async Task<DecisionProjectRulesView> GetProjectRulesAsync(Guid projectId, Guid branchId,
        CancellationToken cancellationToken = default)
    {
        RequireAdministrator();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = RequireProject(session, projectId, groupOnly: true);
        RequireBranch(session, projectId, branchId);
        var record = session.QueryNoTracking<DecisionProjectRulesRecord>().SingleOrDefault(row => row.ProjectId == projectId);
        var scope = ResolveCandidates(session, project.TeamId, projectId, branchId);
        return ProjectRulesView(projectId, branchId, record?.Version ?? 0, ReadRules(record?.RulesJson), scope);
    }

    public Task<CommandResult<DecisionProjectRulesView>> SaveProjectRulesAsync(Guid projectId,
        SaveDecisionProjectRulesCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.rules.save", projectId, options, command, context =>
        {
            var project = RequireProject(context.Session, projectId, groupOnly: true);
            RequireBranch(context.Session, projectId, command.BranchId);
            var scope = ResolveCandidates(context.Session, project.TeamId, projectId, command.BranchId);
            var existing = context.Session.Query<DecisionProjectRulesRecord>().SingleOrDefault(row => row.ProjectId == projectId);
            RequireVersion(command.ExpectedVersion, existing?.Version ?? 0);
            var rules = ValidateRuleEdits(command.Rules, ReadRules(existing?.RulesJson), scope);
            var record = existing ?? DecisionProjectRulesRecord.Create(projectId);
            if (existing is null) context.Session.Add(record);
            record.Update(SerializeRules(rules));
            context.Emit("decision.routing_rules.changed", projectId, record.Version, new { version = record.Version });
            return ProjectRulesView(projectId, command.BranchId, record.Version, rules, scope);
        }, cancellationToken);

    public Task<CommandResult<DecisionPresetImportResult>> ImportPresetAsync(Guid projectId,
        ImportDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.rules.import", projectId, options, command, context =>
        {
            var project = RequireProject(context.Session, projectId, groupOnly: true);
            RequireBranch(context.Session, projectId, command.BranchId);
            var preset = context.Session.QueryNoTracking<DecisionPresetRecord>()
                .SingleOrDefault(row => row.TeamId == project.TeamId && row.Id == command.PresetId)
                ?? throw Fail.NotFound("Decision preset");
            RequireVersion(command.ExpectedPresetVersion, preset.Version);
            var existing = context.Session.Query<DecisionProjectRulesRecord>().SingleOrDefault(row => row.ProjectId == projectId);
            RequireVersion(command.ExpectedVersion, existing?.Version ?? 0);
            if (command.Mode is not ("merge" or "replace"))
                throw Fail.Validation("Import mode must be merge or replace.", "mode");
            var existingRules = ReadRules(existing?.RulesJson);
            var presetRules = ReadRules(preset.RulesJson);
            RequireMultiTargetSupport(presetRules);
            if (command.Mode == "replace") RequireMultiTargetSupport(existingRules);
            if (!DecisionClientCapabilityContext.SupportsRuleTargets)
            {
                if (command.Mode == "replace" && existingRules.Any(rule => rule.AgentId == Guid.Empty))
                {
                    throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                        "This group has free-text friend targets that cannot be overwritten by an older desktop client. Upgrade the desktop client before replacing rules.");
                }

                if (presetRules.Any(rule => rule.AgentId == Guid.Empty))
                {
                    throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                        "This preset contains free-text friend targets. Upgrade the desktop client before importing it.");
                }
            }
            var rules = command.Mode == "merge" ? existingRules.ToList() : [];
            var existingKeys = rules.Select(rule => rule.TaskText.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var skipped = 0;
            foreach (var entry in presetRules)
            {
                if (!existingKeys.Add(entry.TaskText.Trim())) { skipped++; continue; }
                rules.Add(entry with { Id = Guid.NewGuid() });
                added++;
            }
            if (rules.Count > DecisionContract.MaxRules)
                throw Fail.Validation("The imported rule set exceeds the configured row limit.", "rules");
            var record = existing ?? DecisionProjectRulesRecord.Create(projectId);
            if (existing is null) context.Session.Add(record);
            record.Update(SerializeRules(rules));
            context.Emit("decision.routing_rules.changed", projectId, record.Version, new { version = record.Version });
            var scope = ResolveCandidates(context.Session, project.TeamId, projectId, command.BranchId);
            return new DecisionPresetImportResult
            {
                Rules = ProjectRulesView(projectId, command.BranchId, record.Version, rules, scope),
                ImportedCount = added, SkippedCount = skipped
            };
        }, cancellationToken);

    private static void RequireTeam(IDataSession session, Guid teamId)
    {
        if (!session.QueryNoTracking<Team>().Any(team => team.Id == teamId)) throw Fail.NotFound("Team");
    }

    private static Project RequireProject(IDataSession session, Guid projectId, bool groupOnly)
    {
        var project = session.QueryNoTracking<Project>().SingleOrDefault(row => row.Id == projectId && row.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");
        if (project.IsTaskConversation || (groupOnly && project.IsDirect))
            throw Fail.Validation("Decision routing rules are available only in group conversations.", "project_id");
        return project;
    }

    private static void RequireBranch(IDataSession session, Guid projectId, Guid branchId)
    {
        if (!session.QueryNoTracking<ConversationBranch>().Any(row =>
                row.ProjectId == projectId && row.BranchId == branchId && row.DeletedAt == null))
            throw Fail.NotFound("Conversation branch");
    }

    private static DecisionRuleDraft[] ReadRules(string? json)
    {
        if (json is null) return [];
        try
        {
            return JsonSerializer.Deserialize<DecisionRuleDraft[]>(json, HarnessJson.Options)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw ProviderFailure(HarnessHub.Contracts.Errors.BusinessErrorCodes.DecisionProviderConfigError);
        }
    }

    private static string SerializeRules(IEnumerable<DecisionRuleDraft> rules)
        => JsonSerializer.Serialize(rules, HarnessJson.Options);

    private static void RequireMultiTargetSupport(IEnumerable<DecisionRuleDraft> rules)
    {
        if (!DecisionClientCapabilityContext.SupportsRuleMultiTargets && rules.Any(rule => rule?.AdditionalAgentIds is { Count: > 0 }))
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                "This rule set includes multiple friends for a task. Upgrade the desktop client to manage it.");
    }

    private static IEnumerable<Guid> BoundAgentIds(DecisionRuleDraft rule)
        => rule.AgentId == Guid.Empty ? [] : (rule.AdditionalAgentIds ?? []).Prepend(rule.AgentId);

    private static DecisionRuleDraft[] ValidateRuleEdits(IReadOnlyList<DecisionRuleDraft> drafts,
        IReadOnlyList<DecisionRuleDraft> previous, CandidateScope scope)
    {
        if (drafts is null || drafts.Count > DecisionContract.MaxRules)
            throw Fail.Validation("Too many Decision rules.", "rules");
        RequireMultiTargetSupport(previous);
        RequireMultiTargetSupport(drafts);
        if (!DecisionClientCapabilityContext.SupportsRuleTargets
            && (previous.Any(rule => rule.AgentId == Guid.Empty)
                || drafts.Any(draft => draft is not null && (draft.AgentId == Guid.Empty || draft.TargetText is not null))))
        {
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                "This rule set contains free-text friend targets. Upgrade the desktop client before editing it.");
        }
        var previousById = previous.ToDictionary(rule => rule.Id);
        var ids = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DecisionRuleDraft>(drafts.Count);
        foreach (var draft in drafts)
        {
            if (draft is null) throw Fail.Validation("A rule row is required.", "rules");
            var taskText = RequiredText(draft.TaskText, "task_text", DecisionContract.MaxTaskTextChars, allowMultiline: true);
            if (!keys.Add(taskText)) throw Fail.Validation("Task descriptions in one rule set must be unique.", "task_text");
            var ruleId = draft.Id == Guid.Empty ? Guid.NewGuid() : draft.Id;
            var old = previousById.GetValueOrDefault(ruleId);
            if (draft.Id != Guid.Empty && old is null)
                throw Fail.Validation("The rule id does not belong to this rule set; use an empty id for new rows.", "rules");
            if (!ids.Add(ruleId)) throw Fail.Validation("Duplicate rule id.", "rules");
            if (draft.AgentId == Guid.Empty)
            {
                if (draft.AdditionalAgentIds is { Count: > 0 })
                    throw Fail.Validation("Additional friends require a bound agent_id.", "additional_agent_ids");
                var targetText = RequiredText(draft.TargetText, "target_text", DecisionContract.MaxTargetTextChars);
                if (scope.TryMatchUniqueAvailable(targetText, out var matchedAgentId))
                {
                    result.Add(new DecisionRuleDraft { Id = ruleId, TaskText = taskText, AgentId = matchedAgentId });
                }
                else
                {
                    result.Add(new DecisionRuleDraft { Id = ruleId, TaskText = taskText, AgentId = Guid.Empty, TargetText = targetText });
                }
            }
            else
            {
                if (draft.TargetText is not null)
                    throw Fail.Validation("A rule cannot specify both agent_id and target_text.", "target_text");
                // An unavailable binding can stay on its original rule even if the first friend changes.
                var previousTargets = old is null ? null : BoundAgentIds(old).ToHashSet();
                var selected = new HashSet<Guid>();
                foreach (var agentId in BoundAgentIds(draft))
                {
                    if (agentId == Guid.Empty || !selected.Add(agentId))
                        throw Fail.Validation("Each selected friend must have a distinct, non-empty id.", "additional_agent_ids");
                    if (scope.State(agentId).State != "available" && previousTargets?.Contains(agentId) != true)
                        throw Fail.Validation("Select a friend available in this rule scope.",
                            agentId == draft.AgentId ? "agent_id" : "additional_agent_ids");
                }
                result.Add(draft with { Id = ruleId, TaskText = taskText, AdditionalAgentIds = draft.AdditionalAgentIds?.ToArray() });
            }
        }
        return result.ToArray();
    }

    private static DecisionPresetCatalogView PresetCatalog(Guid teamId, CandidateScope scope, IEnumerable<DecisionPresetRecord> records)
        => new()
        {
            TeamId = teamId, Candidates = scope.Options,
            Presets = records.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Id)
                .Select(row =>
                {
                    var rules = ReadRules(row.RulesJson);
                    return new DecisionPresetSummary
                    {
                        PresetId = row.Id, Name = row.Name, Version = row.Version, RuleCount = rules.Length,
                        InvalidRuleCount = rules.Count(rule => rule.AgentId == Guid.Empty ||
                            BoundAgentIds(rule).Any(id => scope.State(id).State != "available"))
                    };
                }).ToArray()
        };

    private static DecisionPresetView PresetView(DecisionPresetRecord record, CandidateScope scope)
        => new()
        {
            TeamId = record.TeamId, PresetId = record.Id, Name = record.Name, Version = record.Version,
            Rules = RulesView(ReadRules(record.RulesJson), scope), Candidates = scope.Options
        };

    private static DecisionProjectRulesView ProjectRulesView(Guid projectId, Guid branchId, int version,
        IEnumerable<DecisionRuleDraft> rules, CandidateScope scope)
        => new()
        {
            ProjectId = projectId, BranchId = branchId, Version = version,
            Rules = RulesView(rules, scope), Candidates = scope.Options
        };

    private static DecisionRuleView[] RulesView(IEnumerable<DecisionRuleDraft> rules, CandidateScope scope)
        => rules.Select(rule =>
        {
            if (rule.AgentId == Guid.Empty)
            {
                return new DecisionRuleView
                {
                    Id = rule.Id,
                    TaskText = rule.TaskText,
                    AgentId = Guid.Empty,
                    AgentDisplayName = rule.TargetText,
                    TargetText = rule.TargetText,
                    AgentState = "unbound"
                };
            }

            var (state, name) = scope.State(rule.AgentId);
            return new DecisionRuleView
            {
                Id = rule.Id, TaskText = rule.TaskText, AgentId = rule.AgentId,
                AgentDisplayName = name, AgentState = state,
                AdditionalAgents = rule.AdditionalAgentIds?.Select(id =>
                {
                    var (agentState, agentName) = scope.State(id);
                    return new DecisionRuleAgentView(id, agentName, agentState);
                }).ToArray()
            };
        }).ToArray();

    /// <summary>The same current database projection drives management, validation and actual routing.</summary>
    private static CandidateScope ResolveCandidates(IDataSession session, Guid teamId, Guid? projectId, Guid? branchId)
    {
        var agents = session.QueryNoTracking<Agent>().Where(agent => agent.TeamId == teamId)
            .ToList().ToDictionary(agent => agent.Id);
        var clones = session.QueryNoTracking<FriendCloneState>().Where(clone => clone.TeamId == teamId)
            .ToList().ToDictionary(clone => clone.AgentId, clone => clone.BranchId);
        var members = projectId is { } id
            ? session.QueryNoTracking<ProjectMember>().Where(member => member.ProjectId == id).ToList()
                .ToDictionary(member => member.AgentId)
            : null;
        return new CandidateScope(agents, clones, members, branchId);
    }

    private sealed class CandidateScope(
        IReadOnlyDictionary<Guid, Agent> agents,
        IReadOnlyDictionary<Guid, Guid> clones,
        IReadOnlyDictionary<Guid, ProjectMember>? members,
        Guid? branchId)
    {
        public (string State, string? Name) State(Guid agentId)
        {
            if (!agents.TryGetValue(agentId, out var agent)) return ("unknown", null);
            if (agent.Archived) return ("archived", agent.Name);
            if (members is null)
                return clones.ContainsKey(agentId) ? ("unknown", null) : ("available", agent.Name);
            if (!members.TryGetValue(agentId, out var member)) return ("not_in_project", agent.Name);
            var scope = member.ScopeBranchId ?? (clones.TryGetValue(agentId, out var cloneBranch) ? cloneBranch : (Guid?)null);
            return scope is not null && scope != branchId ? ("not_in_branch", agent.Name) : ("available", agent.Name);
        }

        public IReadOnlyList<DecisionAgentOption> Options => agents.Values
            .Where(agent => State(agent.Id).State == "available")
            .OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase).ThenBy(agent => agent.Id)
            .Select(agent => new DecisionAgentOption(agent.Id, agent.Name,
                clones.ContainsKey(agent.Id) || (members?.GetValueOrDefault(agent.Id)?.ScopeBranchId is not null)))
            .ToArray();

        public bool TryMatchUniqueAvailable(string targetText, out Guid agentId)
        {
            var matches = Options
                .Where(option => string.Equals(option.DisplayName.Trim(), targetText, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            if (matches.Length == 1)
            {
                agentId = matches[0].AgentId;
                return true;
            }

            agentId = Guid.Empty;
            return false;
        }
    }
}

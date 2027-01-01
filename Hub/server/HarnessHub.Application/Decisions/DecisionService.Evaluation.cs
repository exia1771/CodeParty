using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using System.Text.Json;

namespace HarnessHub.Application.Decisions;

public sealed partial class DecisionService
{
    private const string Unmatched = "unmatched";
    private const int MaxQuestionText = 16_000;
    private const int MaxRequestText = 250_000;
    private const double DefaultConfidence = 0.60;
    private const double DefaultMargin = 0.15;

    public async Task<DecisionEvaluationResult> EvaluateAsync(Guid projectId, Guid? branchId,
        DecisionEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        Invocation invocation;
        Guid agentId;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            (_, agentId) = RequireCaller(session, projectId, branchId, groupOnly: false);
            invocation = ActiveInvocation(session);
        }
        return await CallProviderAsync(invocation, request, agentId, cancellationToken);
    }

    public async Task<DecisionRouteResult> RouteAsync(Guid projectId, Guid branchId, DecisionRouteRequest request,
        CancellationToken cancellationToken = default)
    {
        var task = RequiredText(request.TaskText, "task_text", 16_000, allowMultiline: true);
        var minConfidence = Threshold(request.MinConfidence, DefaultConfidence, "min_confidence");
        var minMargin = Threshold(request.MinMargin, DefaultMargin, "min_margin");
        if (request.Context?.Length > DecisionContract.MaxInputChars)
            throw Fail.Validation("Decision context is too long.", "context");
        Invocation invocation;
        Guid agentId;
        int rulesVersion;
        Candidate[] candidates;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            var (project, caller) = RequireCaller(session, projectId, branchId, groupOnly: true);
            agentId = caller;
            invocation = ActiveInvocation(session);
            var capability = invocation.Provider.Descriptor.Capabilities;
            if (!capability.QuestionKinds.Contains("choice", StringComparer.Ordinal) ||
                !capability.ProvidesConfidence || !capability.ProvidesProbabilities)
                throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);
            var record = session.QueryNoTracking<DecisionProjectRulesRecord>().SingleOrDefault(row => row.ProjectId == projectId);
            rulesVersion = record?.Version ?? 0;
            var scope = ResolveCandidates(session, project.TeamId, projectId, branchId);
            candidates = ReadRules(record?.RulesJson)
                .SelectMany(BoundAgentIds, (rule, id) => (AgentId: id, rule.TaskText))
                .Where(target => scope.State(target.AgentId).State == "available")
                .GroupBy(target => target.AgentId).OrderBy(group => group.Key)
                .Select((group, index) => new Candidate($"candidate_{index}", group.Key,
                    group.Select(target => target.TaskText).ToArray())).ToArray();
        }

        if (candidates.Length == 0) return EmptyRoute();
        if (candidates.Length >= invocation.Provider.Descriptor.Capabilities.MaxOptions)
            throw Fail.Validation("Too many eligible Decision candidates for the active provider.", "candidates");

        var options = candidates.Select(candidate => new DecisionChoiceOption(candidate.Alias,
            string.Join("\n", candidate.RuleTexts))).Append(new DecisionChoiceOption(Unmatched,
            "No candidate's configured work descriptions fit the task, or the input is insufficient to choose reliably.")).ToArray();
        var input = string.IsNullOrWhiteSpace(request.Context) ? task : $"Task:\n{task}\n\nContext:\n{request.Context}";
        var decision = await CallProviderAsync(invocation, new DecisionEvaluationRequest
        {
            Input = input,
            Questions = [new DecisionQuestion
            {
                Id = "route", Kind = "choice",
                Instructions = "Choose the candidate whose configured work descriptions best match the task. If no description fits, or information is insufficient, choose the unmatched option.",
                Options = options
            }]
        }, agentId, cancellationToken);
        var answer = decision.Answers.Single();
        var probabilities = answer.Probabilities!; // enforced by provider capability and ValidateResult
        var confidence = answer.Confidence!.Value;
        var selected = answer.SelectedOptionId!;
        var topProbability = probabilities[selected];
        var second = probabilities.Where(pair => pair.Key != selected).Max(pair => pair.Value);
        var status = selected == Unmatched ? "no_match"
            : topProbability < minConfidence || confidence < minConfidence || topProbability - second < minMargin
                ? "low_confidence" : "matched";
        var recommended = status == "matched" ? candidates.Single(candidate => candidate.Alias == selected).AgentId : (Guid?)null;

        // Calls never hold a database transaction across the network. Revalidate before returning a recommendation.
        CandidateScope currentScope;
        bool rulesChanged;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            var (project, _) = RequireCaller(session, projectId, branchId, groupOnly: true);
            var current = session.QueryNoTracking<DecisionProjectRulesRecord>().SingleOrDefault(row => row.ProjectId == projectId);
            rulesChanged = (current?.Version ?? 0) != rulesVersion;
            currentScope = ResolveCandidates(session, project.TeamId, projectId, branchId);
        }
        var ranked = candidates.Where(candidate => currentScope.State(candidate.AgentId).State == "available")
            .Select(candidate => new DecisionRouteCandidate
            {
                AgentId = candidate.AgentId, DisplayName = currentScope.State(candidate.AgentId).Name!,
                Probability = probabilities[candidate.Alias], RuleTexts = candidate.RuleTexts
            }).OrderByDescending(candidate => candidate.Probability).ThenBy(candidate => candidate.AgentId).ToArray();
        if (ranked.Length == 0)
        {
            status = "no_candidates";
            recommended = null;
        }
        else if (rulesChanged || (recommended is { } id && !ranked.Any(candidate => candidate.AgentId == id)))
        {
            status = "low_confidence";
            recommended = null;
        }
        return new DecisionRouteResult
        {
            Status = status, RecommendedAgentId = recommended, Confidence = confidence,
            UnmatchedProbability = probabilities[Unmatched], Candidates = ranked, Usage = decision.Usage
        };
    }

    private sealed record Candidate(string Alias, Guid AgentId, IReadOnlyList<string> RuleTexts);

    private static DecisionRouteResult EmptyRoute() => new() { Status = "no_candidates", Candidates = [] };

    private static double Threshold(double? requested, double fallback, string field)
    {
        if (requested is null) return fallback;
        if (!double.IsFinite(requested.Value) || requested.Value is < 0 or > 1)
            throw Fail.Validation("The threshold must be between zero and one.", field);
        return requested.Value;
    }

    private (Project Project, Guid AgentId) RequireCaller(IDataSession session, Guid projectId, Guid? branchId, bool groupOnly)
    {
        var principal = accessor.Current;
        if (principal.Kind != PrincipalKind.Connector || principal.AgentId is not { } agentId ||
            principal.ConnectorId is not { } connectorId || !principal.CanAccess(projectId))
            throw Fail.NotFound("Project");
        var project = RequireProject(session, projectId, groupOnly);
        if (principal.TeamId is { } teamId && teamId != project.TeamId)
            throw Fail.NotFound("Project");
        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(row => row.Id == agentId && row.TeamId == project.TeamId);
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(row => row.ProjectId == projectId && row.AgentId == agentId);
        if (agent is null || agent.Archived || member is null)
            throw Fail.Forbidden("Only a current member may call Decision tools.");
        var cloneBranch = session.QueryNoTracking<FriendCloneState>().Where(row => row.AgentId == agentId)
            .Select(row => (Guid?)row.BranchId).SingleOrDefault();
        var scopedBranch = member.ScopeBranchId ?? cloneBranch;
        if (scopedBranch is { } scope && branchId is { } requested && requested != scope)
            throw Fail.Forbidden("This friend is not visible in the requested branch.");
        var effectiveBranch = branchId ?? scopedBranch;
        if (effectiveBranch is { } branch)
        {
            RequireBranch(session, projectId, branch);
            // Selected automatic participation connectors must use the matching open route, not a hidden session.
            if (member.ParticipationConnectorId == connectorId)
            {
                var route = BranchSessions.Find(session, member, project, branch);
                if (route is null || !BranchSessions.IsOpen(route))
                    throw Fail.Forbidden("No current session is available in the requested branch.");
            }
        }
        return (project, agentId);
    }

    private async Task<DecisionEvaluationResult> CallProviderAsync(Invocation invocation,
        DecisionEvaluationRequest request, Guid agentId, CancellationToken cancellationToken)
    {
        ValidateRequest(request, invocation.Provider.Descriptor.Capabilities);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = limiter.Acquire(agentId, clock.UtcNow);
        try
        {
            var result = await invocation.Provider.EvaluateAsync(invocation.Configuration, request, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ValidateResult(request, result, invocation.Provider.Descriptor.Capabilities);
            return result;
        }
        catch (DecisionProviderException exception) { throw ProviderFailure(exception); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw ProviderFailure(BusinessErrorCodes.DecisionProviderTimeout, retryable: true); }
        catch (OperationCanceledException) { throw; }
        catch (BusinessException exception)
        {
            // The central validator emits fixed safe protocol errors. Do not trust arbitrary provider messages.
            throw ProviderFailure(exception.Code, exception.Retryable);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        { throw ProviderFailure(BusinessErrorCodes.DecisionProviderUnavailable, retryable: true); }
        catch (Exception)
        {
            // The provider is an external boundary. Do not include exception text or input in diagnostics/errors.
            throw ProviderFailure(BusinessErrorCodes.DecisionProviderProtocolError);
        }
    }

    private static void ValidateRequest(DecisionEvaluationRequest request, DecisionProviderCapabilities capabilities)
    {
        if (!capabilities.InputKinds.Contains("text", StringComparer.Ordinal))
            throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);
        ValidateText(request.Input, "input", DecisionContract.MaxInputChars, false);
        if (request.Questions is null || request.Questions.Count < 1 ||
            request.Questions.Count > Math.Min(DecisionContract.MaxQuestions, capabilities.MaxQuestions))
            throw Fail.Validation("The number of Decision questions is outside the supported range.", "questions");

        long total = request.Input.Length;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in request.Questions)
        {
            if (question is null || question.Options is null || question.Levels is null)
                throw Fail.Validation("A valid Decision question is required.", "questions");
            if (!ValidOpaqueId(question.Id) || !ids.Add(question.Id))
                throw Fail.Validation("Question identifiers must be unique and nonempty.", "questions");
            if (!capabilities.QuestionKinds.Contains(question.Kind, StringComparer.Ordinal))
                throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);
            ValidateText(question.Instructions, "instructions", MaxQuestionText, false);
            total += question.Instructions.Length + question.Id.Length;
            if (question.Kind == "binary")
            {
                if (question.Options.Count != 0 || question.Levels.Count != 0)
                    throw Fail.Validation("Binary questions do not accept options or levels.", "questions");
                foreach (var description in new[] { question.TrueDescription, question.FalseDescription })
                {
                    if (description is null) continue;
                    ValidateText(description, "criteria", MaxQuestionText, true);
                    total += description.Length;
                }
            }
            else if (question.Kind == "choice")
            {
                if (question.Options.Count < 2 || question.Options.Count > capabilities.MaxOptions ||
                    question.Levels.Count != 0 || question.TrueDescription is not null || question.FalseDescription is not null)
                    throw Fail.Validation("Choice questions require a supported number of options only.", "options");
                var optionIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var option in question.Options)
                {
                    if (option is null || !ValidOpaqueId(option.Id) || !optionIds.Add(option.Id))
                        throw Fail.Validation("Choice option identifiers must be unique.", "options");
                    ValidateText(option.Description, "description", MaxQuestionText, true);
                    total += option.Id.Length + option.Description.Length;
                }
            }
            else if (question.Kind == "score")
            {
                if (question.Levels.Count < 2 || question.Levels.Count > capabilities.MaxScoreLevels ||
                    question.Options.Count != 0 || question.TrueDescription is not null || question.FalseDescription is not null)
                    throw Fail.Validation("Score questions require an ordered list of levels only.", "levels");
                foreach (var level in question.Levels)
                {
                    ValidateText(level, "levels", MaxQuestionText, false);
                    total += level.Length;
                }
            }
            else throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);
            if (total > MaxRequestText) throw Fail.Validation("Combined Decision input and criteria are too long.", "questions");
        }
    }

    private static bool ValidOpaqueId(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128 && !value.Any(char.IsControl);

    private static void ValidateText(string? value, string field, int max, bool allowEmpty)
    {
        if (value is null || value.Length > max || (!allowEmpty && string.IsNullOrWhiteSpace(value)) ||
            value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            throw Fail.Validation("The Decision text is invalid or exceeds its allowed length.", field);
    }

    private static void ValidateResult(DecisionEvaluationRequest request, DecisionEvaluationResult result,
        DecisionProviderCapabilities capabilities)
    {
        if (result.Answers is null || result.Answers.Count != request.Questions.Count)
            throw InvalidProviderResult();
        var questions = request.Questions.ToDictionary(question => question.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var answer in result.Answers)
        {
            if (!questions.TryGetValue(answer.Id, out var question) || !seen.Add(answer.Id) || answer.Kind != question.Kind ||
                (capabilities.ProvidesConfidence && answer.Confidence is null) ||
                (answer.Confidence is { } confidence && !Probability(confidence)))
                throw InvalidProviderResult();
            switch (question.Kind)
            {
                case "binary":
                    if (answer.ProbabilityTrue is not { } binary || !Probability(binary)) throw InvalidProviderResult();
                    break;
                case "choice":
                {
                    var options = question.Options.Select(option => option.Id).ToHashSet(StringComparer.Ordinal);
                    if (answer.SelectedOptionId is not { } selected || !options.Contains(selected))
                        throw InvalidProviderResult();
                    ValidateDistribution(answer.Probabilities, options, capabilities.ProvidesProbabilities);
                    if (answer.Probabilities is { } probability && probability[selected] + 1e-6 < probability.Values.Max())
                        throw InvalidProviderResult();
                    break;
                }
                case "score":
                    if (answer.ExpectedScore is not { } score || !double.IsFinite(score) || score < 0 || score > question.Levels.Count - 1)
                        throw InvalidProviderResult();
                    ValidateDistribution(answer.Probabilities,
                        Enumerable.Range(0, question.Levels.Count).Select(index => index.ToString(System.Globalization.CultureInfo.InvariantCulture))
                            .ToHashSet(StringComparer.Ordinal), capabilities.ProvidesProbabilities);
                    break;
            }
        }
        if (result.Usage is { } usage && (usage.InputTokens is < 0 || usage.OutputTokens is < 0 || usage.TotalTokens is < 0))
            throw InvalidProviderResult();
    }

    private static void ValidateDistribution(IReadOnlyDictionary<string, double>? probabilities, HashSet<string> expected,
        bool required)
    {
        if (probabilities is null)
        {
            if (required) throw InvalidProviderResult();
            return;
        }
        if (probabilities.Count != expected.Count || !expected.SetEquals(probabilities.Keys) ||
            probabilities.Values.Any(value => !Probability(value)) || Math.Abs(probabilities.Values.Sum() - 1) > 0.02)
            throw InvalidProviderResult();
    }

    private static bool Probability(double value) => double.IsFinite(value) && value is >= 0 and <= 1;

    private static BusinessException InvalidProviderResult()
        => ProviderFailure(BusinessErrorCodes.DecisionProviderProtocolError);
}

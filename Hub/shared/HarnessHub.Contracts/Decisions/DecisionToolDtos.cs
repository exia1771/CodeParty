using System.Text.Json.Serialization;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Contracts.Decisions;

public sealed record DecisionChoiceOption(string Id, string Description);

public sealed record DecisionQuestion
{
    public required string Id { get; init; }
    /// <summary>binary, choice, or score; providers advertise supported kinds.</summary>
    public required string Kind { get; init; }
    public required string Instructions { get; init; }
    public string? TrueDescription { get; init; }
    public string? FalseDescription { get; init; }
    public IReadOnlyList<DecisionChoiceOption> Options { get; init; } = [];
    public IReadOnlyList<string> Levels { get; init; } = [];
    public override string ToString() => "DecisionQuestion (content redacted)";
}

public sealed record DecisionEvaluationRequest
{
    public required string Input { get; init; }
    public required IReadOnlyList<DecisionQuestion> Questions { get; init; }
    public override string ToString() => "DecisionEvaluationRequest (content redacted)";
}

public sealed record DecisionAnswer
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public double? ProbabilityTrue { get; init; }
    public string? SelectedOptionId { get; init; }
    public double? ExpectedScore { get; init; }
    public double? Confidence { get; init; }
    [JsonConverter(typeof(ExactKeyMapConverter<double>))]
    public IReadOnlyDictionary<string, double>? Probabilities { get; init; }
    [JsonConverter(typeof(ExactKeyMapConverter<string>))]
    public IReadOnlyDictionary<string, string>? Legend { get; init; }
}

public sealed record DecisionUsage
{
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? TotalTokens { get; init; }
}

public sealed record DecisionEvaluationResult
{
    public required IReadOnlyList<DecisionAnswer> Answers { get; init; }
    public DecisionUsage? Usage { get; init; }
}

public sealed record DecisionRouteRequest
{
    public required string TaskText { get; init; }
    public string? Context { get; init; }
    public double? MinConfidence { get; init; }
    public double? MinMargin { get; init; }
    public override string ToString() => "DecisionRouteRequest (content redacted)";
}

public sealed record DecisionRouteCandidate
{
    public required Guid AgentId { get; init; }
    public required string DisplayName { get; init; }
    public required double Probability { get; init; }
    /// <summary>The configured descriptions, not a provider-generated explanation.</summary>
    public required IReadOnlyList<string> RuleTexts { get; init; }
}

public sealed record DecisionRouteResult
{
    /// <summary>no_candidates, no_match, low_confidence, or matched.</summary>
    public required string Status { get; init; }
    public Guid? RecommendedAgentId { get; init; }
    public double? Confidence { get; init; }
    public double? UnmatchedProbability { get; init; }
    public required IReadOnlyList<DecisionRouteCandidate> Candidates { get; init; }
    public DecisionUsage? Usage { get; init; }
}

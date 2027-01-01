using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Contracts.Decisions;

public static class DecisionContract
{
    /// <summary>Advertised in the existing meta.ui_capabilities list; absence means an older Hub.</summary>
    public const string Capability = "decision-api/1";
    /// <summary>Advertised alongside decision-api/1 when free-text rule targets (target_text / unbound) are supported.</summary>
    public const string RuleTargetsCapability = "decision-rule-targets/1";
    /// <summary>Allows a rule to bind multiple friends while keeping the first in agent_id.</summary>
    public const string RuleMultiTargetsCapability = "decision-rule-multi-targets/1";
    /// <summary>Advertised alongside decision-api/1 when deleting configured providers is supported.</summary>
    public const string ProviderDeleteCapability = "decision-provider-delete/1";
    public const int MaxQuestions = 50;
    public const int MaxInputChars = 100_000;
    public const int DefaultTimeoutMs = 15_000;
    public const int MinTimeoutMs = 1_000;
    public const int MaxTimeoutMs = 60_000;
    public const int MaxRules = 256;
    public const int MaxTaskTextChars = 1_000;
    public const int MaxTargetTextChars = 100;
}

public sealed record DecisionProviderOption(string Value, string Label);

public sealed record DecisionProviderField
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    /// <summary>text, secret, number, select or url.</summary>
    public required string Kind { get; init; }
    public bool Required { get; init; }
    [JsonPropertyName("default")] public JsonElement? DefaultValue { get; init; }
    public IReadOnlyList<DecisionProviderOption> Options { get; init; } = [];
    public string? Description { get; init; }
}

public sealed record DecisionProviderCapabilities
{
    public IReadOnlyList<string> InputKinds { get; init; } = ["text"];
    public required IReadOnlyList<string> QuestionKinds { get; init; }
    public int MaxQuestions { get; init; } = 1;
    public int MaxOptions { get; init; } = 2;
    public int MaxScoreLevels { get; init; } = 2;
    public bool ProvidesConfidence { get; init; }
    public bool ProvidesProbabilities { get; init; }
}

public sealed record DecisionProviderTypeView
{
    public required string TypeKey { get; init; }
    public required string DisplayName { get; init; }
    public bool Experimental { get; init; }
    public string? Description { get; init; }
    public string? DocumentationUrl { get; init; }
    public string? DataTermsUrl { get; init; }
    public required DecisionProviderCapabilities Capabilities { get; init; }
    public required IReadOnlyList<DecisionProviderField> Fields { get; init; }
}

/// <summary>Only public configuration values and per-field credential presence cross the read boundary.</summary>
public sealed record DecisionProviderView
{
    public required Guid ProviderId { get; init; }
    public required string Name { get; init; }
    public required string TypeKey { get; init; }
    public bool Enabled { get; init; }
    [JsonConverter(typeof(ExactKeyMapConverter<JsonElement>))]
    public IReadOnlyDictionary<string, JsonElement> Values { get; init; } = new Dictionary<string, JsonElement>();
    [JsonConverter(typeof(ExactKeyMapConverter<bool>))]
    public IReadOnlyDictionary<string, bool> HasSecrets { get; init; } = new Dictionary<string, bool>();
    /// <summary>inherit or direct.</summary>
    public string ProxyMode { get; init; } = "inherit";
    public int TimeoutMs { get; init; } = DecisionContract.DefaultTimeoutMs;
}

public sealed record DecisionProviderCatalogView
{
    public required int Version { get; init; }
    public Guid? ActiveProviderId { get; init; }
    public required IReadOnlyList<DecisionProviderTypeView> Types { get; init; }
    public required IReadOnlyList<DecisionProviderView> Providers { get; init; }
}

public sealed record DecisionSecretEdit
{
    /// <summary>keep, replace, or clear. Omitting a field preserves it.</summary>
    public required string Action { get; init; }
    public string? Value { get; init; }
    public override string ToString() => "DecisionSecretEdit (credential redacted)";
}

public sealed record DecisionProviderDraft
{
    public required string Name { get; init; }
    public required string TypeKey { get; init; }
    [JsonConverter(typeof(ExactKeyMapConverter<JsonElement>))]
    public IReadOnlyDictionary<string, JsonElement> Values { get; init; } = new Dictionary<string, JsonElement>();
    [JsonConverter(typeof(ExactKeyMapConverter<DecisionSecretEdit>))]
    public IReadOnlyDictionary<string, DecisionSecretEdit> Secrets { get; init; } = new Dictionary<string, DecisionSecretEdit>();
    public string ProxyMode { get; init; } = "inherit";
    public int TimeoutMs { get; init; } = DecisionContract.DefaultTimeoutMs;
    public override string ToString() => "DecisionProviderDraft (configuration redacted)";
}

public sealed record SaveDecisionProviderCommand
{
    /// <summary>Null creates a provider; a non-null id edits the existing type.</summary>
    public Guid? ProviderId { get; init; }
    public required int ExpectedVersion { get; init; }
    public required DecisionProviderDraft Draft { get; init; }
}

public sealed record SetActiveDecisionProviderCommand
{
    public Guid? ProviderId { get; init; }
    public required int ExpectedVersion { get; init; }
}

public sealed record DeleteDecisionProviderCommand
{
    public required Guid ProviderId { get; init; }
    public required int ExpectedVersion { get; init; }
}

public sealed record TestDecisionProviderRequest
{
    public Guid? ProviderId { get; init; }
    /// <summary>Null tests the saved configuration. A draft overlays its credential actions without writing.</summary>
    public DecisionProviderDraft? Draft { get; init; }
}

public sealed record DecisionProviderTestResult
{
    public required bool Ok { get; init; }
    public string? ErrorKind { get; init; }
    public required long ElapsedMs { get; init; }
    public string? Message { get; init; }
    public DecisionUsage? Usage { get; init; }
}

public sealed record DecisionAgentOption(Guid AgentId, string DisplayName, bool IsTemporary = false);

public sealed record DecisionRuleDraft
{
    /// <summary>Empty for a new row; the service allocates its stable identity.</summary>
    public Guid Id { get; init; }
    public required string TaskText { get; init; }
    /// <summary>Explicit bound friend id, or <see cref="Guid.Empty"/> when <see cref="TargetText"/> carries a free-text target.</summary>
    public required Guid AgentId { get; init; }
    /// <summary>Additional distinct friends in selection order, only for a bound rule.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? AdditionalAgentIds { get; init => field = value is { Count: > 0 } ? value : null; }
    /// <summary>Optional free-text recommended friend hint (mutually exclusive with a non-empty <see cref="AgentId"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetText { get; init; }
}

public sealed record DecisionRuleAgentView(Guid AgentId, string? AgentDisplayName, string AgentState);

public sealed record DecisionRuleView
{
    public required Guid Id { get; init; }
    public required string TaskText { get; init; }
    public required Guid AgentId { get; init; }
    public string? AgentDisplayName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DecisionRuleAgentView>? AdditionalAgents { get; init => field = value is { Count: > 0 } ? value : null; }
    /// <summary>Original free-text target when unbound; omitted for bound rows and legacy desktop callers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetText { get; init; }
    /// <summary>available, archived, not_in_project, not_in_branch, unbound, or unknown. Eligibility, not presence.</summary>
    public required string AgentState { get; init; }
}

public sealed record DecisionPresetSummary
{
    public required Guid PresetId { get; init; }
    public required string Name { get; init; }
    public required int Version { get; init; }
    public required int RuleCount { get; init; }
    public required int InvalidRuleCount { get; init; }
}

public sealed record DecisionPresetCatalogView
{
    public required Guid TeamId { get; init; }
    public required IReadOnlyList<DecisionPresetSummary> Presets { get; init; }
    public required IReadOnlyList<DecisionAgentOption> Candidates { get; init; }
}

public sealed record DecisionPresetView
{
    public required Guid TeamId { get; init; }
    public required Guid PresetId { get; init; }
    public required string Name { get; init; }
    public required int Version { get; init; }
    public required IReadOnlyList<DecisionRuleView> Rules { get; init; }
    public required IReadOnlyList<DecisionAgentOption> Candidates { get; init; }
}

public sealed record SaveDecisionPresetCommand
{
    public Guid? PresetId { get; init; }
    /// <summary>Zero when creating a preset.</summary>
    public required int ExpectedVersion { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<DecisionRuleDraft> Rules { get; init; }
}

public sealed record DeleteDecisionPresetCommand
{
    public required int ExpectedVersion { get; init; }
}

public sealed record DecisionProjectRulesView
{
    public required Guid ProjectId { get; init; }
    public required Guid BranchId { get; init; }
    public required int Version { get; init; }
    public required IReadOnlyList<DecisionRuleView> Rules { get; init; }
    public required IReadOnlyList<DecisionAgentOption> Candidates { get; init; }
}

public sealed record SaveDecisionProjectRulesCommand
{
    public required Guid BranchId { get; init; }
    public required int ExpectedVersion { get; init; }
    public required IReadOnlyList<DecisionRuleDraft> Rules { get; init; }
}

public sealed record ImportDecisionPresetCommand
{
    public required Guid BranchId { get; init; }
    public required Guid PresetId { get; init; }
    public required int ExpectedPresetVersion { get; init; }
    public required int ExpectedVersion { get; init; }
    public string Mode { get; init; } = "merge";
}

public sealed record DecisionPresetImportResult
{
    public required DecisionProjectRulesView Rules { get; init; }
    public required int ImportedCount { get; init; }
    public required int SkippedCount { get; init; }
}

public sealed record DecisionServerProxyView
{
    public required int Version { get; init; }
    /// <summary>direct or http; never inherits the process environment.</summary>
    public string Mode { get; init; } = "direct";
    public string? Address { get; init; }
}

public sealed record SetDecisionServerProxyCommand
{
    public required int ExpectedVersion { get; init; }
    public required string Mode { get; init; }
    public string? Address { get; init; }
}

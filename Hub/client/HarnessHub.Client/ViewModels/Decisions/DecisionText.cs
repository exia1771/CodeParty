using HarnessHub.Contracts.Decisions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>Display wording shared by the Decision settings pages and the group rules window.</summary>
public static class DecisionText
{
    public static string UnsupportedNotice => Loc.T("Decision.0084");

    /// <summary>Segoe Fluent glyph + text: rule state is never conveyed by colour alone.</summary>
    public static string StateLabel(string? state) => state switch
    {
        "available" => Loc.T("Decision.0085"),
        "archived" => Loc.T("Decision.0086"),
        "not_in_project" => Loc.T("Decision.0087"),
        "not_in_branch" => Loc.T("Decision.0088"),
        "unbound" => Loc.T("Decision.0170"),
        _ => Loc.T("Decision.0089")
    };

    public static string StateGlyph(string? state) => state == "available" ? "\uE73E" : "\uE7BA";

    public static bool IsAvailable(string? state) => state == "available";

    public static bool AllAvailable(DecisionRuleView rule) =>
        IsAvailable(rule.AgentState) && (rule.AdditionalAgents?.All(a => IsAvailable(a.AgentState)) ?? true);

    public static IEnumerable<DecisionRuleAgentView> Targets(DecisionRuleView rule)
    {
        if (rule.AgentId == Guid.Empty) yield break;
        yield return new(rule.AgentId, rule.AgentDisplayName, rule.AgentState);
        foreach (var agent in rule.AdditionalAgents ?? []) yield return agent;
    }

    public static string AgentName(DecisionRuleView rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.AgentDisplayName)) return rule.AgentDisplayName!;
        if (!string.IsNullOrWhiteSpace(rule.TargetText)) return rule.TargetText!;
        return Loc.T("Decision.0090");
    }

    public static string ProxyModeLabel(string? mode) => mode == "direct" ? Loc.T("Conn.0092") : Loc.T("Decision.0091");

    public static string ErrorKindLabel(string? kind) => kind switch
    {
        null or "" => Loc.T("Decision.0092"),
        "DECISION_PROVIDER_AUTH_FAILED" => Loc.T("Decision.0093"),
        "DECISION_PROVIDER_CONFIG_ERROR" => Loc.T("Decision.0094"),
        "DECISION_RATE_LIMITED" => Loc.T("Decision.0095"),
        "DECISION_PROVIDER_UNAVAILABLE" => Loc.T("Decision.0096"),
        "DECISION_PROVIDER_TIMEOUT" => Loc.T("Decision.0097"),
        "DECISION_PROXY_ERROR" => Loc.T("Decision.0098"),
        "DECISION_PROVIDER_PROTOCOL_ERROR" => Loc.T("Decision.0099"),
        "DECISION_CONTENT_BLOCKED" => Loc.T("Decision.0100"),
        "DECISION_INVALID_REQUEST" => Loc.T("Decision.0101"),
        "DECISION_NOT_CONFIGURED" => Loc.T("Decision.0102"),
        _ => kind
    };

    public static int Clamp(int timeoutMs) => Math.Clamp(timeoutMs, DecisionContract.MinTimeoutMs, DecisionContract.MaxTimeoutMs);
}

using HarnessHub.Contracts.Decisions;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>Display wording shared by the Decision settings pages and the group rules window.</summary>
public static class DecisionText
{
    public const string UnsupportedNotice = "当前 Hub 服务版本不支持 Decision API，请把服务升级到与客户端相同的版本。";

    /// <summary>Segoe Fluent glyph + text: rule state is never conveyed by colour alone.</summary>
    public static string StateLabel(string? state) => state switch
    {
        "available" => "可用",
        "archived" => "好友已归档",
        "not_in_project" => "不在当前群聊",
        "not_in_branch" => "不在当前分支",
        _ => "好友不可用"
    };

    public static string StateGlyph(string? state) => state == "available" ? "\uE73E" : "\uE7BA";

    public static bool IsAvailable(string? state) => state == "available";

    public static string AgentName(DecisionRuleView rule) =>
        string.IsNullOrWhiteSpace(rule.AgentDisplayName) ? "（未知好友）" : rule.AgentDisplayName!;

    public static string ProxyModeLabel(string? mode) => mode == "direct" ? "直连" : "跟随服务端代理";

    public static string ErrorKindLabel(string? kind) => kind switch
    {
        null or "" => "测试失败",
        "DECISION_PROVIDER_AUTH_FAILED" => "鉴权失败（请检查密钥）",
        "DECISION_PROVIDER_CONFIG_ERROR" => "配置有误（模型或地址不可用）",
        "DECISION_RATE_LIMITED" => "已被限流，请稍后再试",
        "DECISION_PROVIDER_UNAVAILABLE" => "Provider 暂时不可用",
        "DECISION_PROVIDER_TIMEOUT" => "请求超时",
        "DECISION_PROXY_ERROR" => "服务端代理连接失败",
        "DECISION_PROVIDER_PROTOCOL_ERROR" => "Provider 返回的结果无法识别",
        "DECISION_CONTENT_BLOCKED" => "测试内容被 Provider 拦截",
        "DECISION_INVALID_REQUEST" => "请求无效",
        "DECISION_NOT_CONFIGURED" => "配置不完整",
        _ => kind
    };

    public static int Clamp(int timeoutMs) => Math.Clamp(timeoutMs, DecisionContract.MinTimeoutMs, DecisionContract.MaxTimeoutMs);
}

using HarnessHub.Contracts.Errors;
using HarnessHub.Remote;

namespace HarnessHub.Client.Data;

/// <summary>A failure translated for people: short wording plus whether trying again can help.</summary>
public sealed record UiError(string Message, string? Code, bool Retryable)
{
    public bool IsVersionConflict => Code == BusinessErrorCodes.VersionConflict;

    public static UiError From(Exception exception) => exception switch
    {
        DesktopTransportException transport => new UiError(
            Connection.ServerConnection.DescribeTransport(transport), transport.Code, transport.Retryable),
        HarnessHubBusinessException business => new UiError(Describe(business), business.Code, business.Retryable),
        AggregateException { InnerException: { } inner } => From(inner),
        Connection.ServerNotConnectedException => new UiError(
            Connection.ServerConnection.Describe(Connection.ServerConnectionState.NotConfigured, null), null, false),
        // A call that began on a connection generation retired by a switch: its view is being replaced.
        ObjectDisposedException => new UiError("连接已切换，请稍候", null, true),
        _ => new UiError("服务暂时不可用，请稍后再试", null, true)
    };

    private static string Describe(HarnessHubBusinessException business) => business.Code switch
    {
        BusinessErrorCodes.ServiceUnreachable => "与 HarnessHub 服务的连接中断或暂时不可达，请检查连接后重试原操作",
        BusinessErrorCodes.DesktopUnauthorized => "本机的租户令牌被拒绝（已失效，或属于另一台电脑），请在 全部设置 → 连接服务 里处理",
        BusinessErrorCodes.UnsupportedContractVersion => "服务版本与客户端不兼容，请把两边更新到同一版本",
        BusinessErrorCodes.VersionConflict => "这条内容刚刚有更新，已经刷新，请再决定一次",
        BusinessErrorCodes.IdempotencyConflict => "这次提交和之前的不一致，没有重复执行",
        BusinessErrorCodes.StorageBusy => "服务的数据库正忙，稍后再试",
        BusinessErrorCodes.ResourceBusy => "相关资源正在使用或接入端暂不可用，请等接入端空闲后再试",
        BusinessErrorCodes.UnsupportedCapability => "当前接入端不支持这项操作",
        BusinessErrorCodes.ParticipationStale => "好友的接入或原生会话已经改变，已刷新；请查看当前会话后再决定",
        BusinessErrorCodes.ValidationError when TargetField(business) is { } field => field switch
        {
            "reviewer_agent_id" => "这位好友现在不能评审这份成果（需要评审权限、仍在群里且不是成果作者）",
            _ => "这位好友现在不能接这件事（可能只能聊天、已离开群、已归档，或 ta 的接入没有这个群的访问）"
        },
        BusinessErrorCodes.ValidationError or BusinessErrorCodes.PayloadTooLarge => $"内容不符合要求：{business.Message}",
        BusinessErrorCodes.NotFound or BusinessErrorCodes.ParentNotFound => "要找的内容已经不存在了",
        BusinessErrorCodes.Forbidden => "没有权限做这件事",
        BusinessErrorCodes.InvalidTransition => "现在的状态不能这样操作",
        // 2026-11-08: the service refuses a folder change once the conversation has any record (code agreed with the server side).
        BusinessErrorCodes.DecisionNotConfigured => "Decision Provider 尚未启用或配置不完整",
        BusinessErrorCodes.DecisionUnsupportedCapability => "当前 Decision Provider 不支持这类判断",
        BusinessErrorCodes.DecisionInvalidRequest => $"Decision 请求无效：{business.Message}",
        BusinessErrorCodes.DecisionContentBlocked => "内容被 Decision Provider 拦截",
        BusinessErrorCodes.DecisionProviderAuthFailed => "Decision Provider 鉴权失败，请检查密钥",
        BusinessErrorCodes.DecisionProviderConfigError => "Decision Provider 配置有误（模型或地址不可用）",
        BusinessErrorCodes.DecisionRateLimited => "Decision Provider 已限流，请稍后再试",
        BusinessErrorCodes.DecisionProviderUnavailable => "Decision Provider 暂时不可用，请稍后再试",
        BusinessErrorCodes.DecisionProviderTimeout => "Decision Provider 请求超时",
        BusinessErrorCodes.DecisionProxyError => "Hub 服务端代理连接失败，请检查 全部设置 → 代理 → 服务端",
        BusinessErrorCodes.DecisionProviderProtocolError => "Decision Provider 返回的结果无法识别",
        BusinessErrorCodes.FolderLocked => "已有聊天记录，文件夹已锁定。只有还没有任何消息的新会话才能更换文件夹。",
        _ => business.Message
    };

    /// <summary>The member field a validation failure names, when it is about who was picked.</summary>
    private static string? TargetField(HarnessHubBusinessException business) =>
        business.Details?.GetValueOrDefault("field") is string field &&
        field is "owner_agent_id" or "target_agent_id" or "reviewer_agent_id" or "to_agent_id"
            ? field
            : null;
}

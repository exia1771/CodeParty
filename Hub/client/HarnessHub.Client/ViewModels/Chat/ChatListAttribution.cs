namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// 列表侧的归属消费契约。形状与桌面只读归属查询一一对应（真实轮次 = branch + membership + action），
/// 列表只按服务端返回的映射展示，自身从不根据时间、位置或当前活跃好友推导归属。
/// 服务端声明落地后由适配器一对一映射；在此之前没有来源，列表一律按未归属展示。
/// </summary>
/// <param name="MembershipId">真实成员身份；不同好友的同一广播 action 不合成一轮。</param>
/// <param name="ActionId">真实 action 身份，不是 native TurnKey，也不是消息 ID。</param>
public sealed record ChatListTurnRef(Guid MembershipId, string ActionId);

/// <summary>后台任务行的真实引用：成员 + 会话 + 任务 ID。</summary>
public sealed record ChatListBackgroundRef(Guid MembershipId, string SessionKey, string TaskId);

/// <summary>一次批量归属查询的输入：全部是列表已加载的真实 ID。</summary>
public sealed record ChatListAttributionQuery
{
    public IReadOnlyList<ChatListTurnRef> Turns { get; init; } = [];

    public IReadOnlyList<Guid> MessageIds { get; init; } = [];

    public IReadOnlyList<string> ActivityIds { get; init; } = [];

    public IReadOnlyList<ChatListBackgroundRef> BackgroundTasks { get; init; } = [];
}

/// <summary>
/// 一条已证实的归属映射。未证明、已清空或历史缺失的字段保持 null；列表把 null 当作「未归属」，
/// 而不是退回到某个近似值。
/// </summary>
public sealed record ChatListTurnAttribution
{
    public required Guid MembershipId { get; init; }

    public required Guid AgentId { get; init; }

    public required string ActionId { get; init; }

    /// <summary>实际投递源事件 ID，与共享契约的 <c>ActivityTurnAttribution.SourceEventId</c> 同类型。</summary>
    public required Guid SourceEventId { get; init; }

    /// <summary>实际投递源消息（包括好友自己的消息）。</summary>
    public Guid? SourceMessageId { get; init; }

    /// <summary>真正可追溯的用户触发消息 / 主楼；证明不了就是 null。</summary>
    public Guid? AnchorMessageId { get; init; }
}

/// <summary>
/// 查询结果：四种映射各自按对应的真实输入 ID 索引——`Turns` 按 `(MembershipId, ActionId)`，
/// 绝不只按 ActionId；`Messages` 按 MessageId；`Activities` 按 ActivityId；`BackgroundTasks` 按引用。
/// 未证实的映射**省略条目**；已返回值里的源消息/锚点可以是 null。查不到就是未知。
/// 页面带回它自己的项目与分支，范围不符的整页会被丢弃。
/// </summary>
public sealed record ChatListAttributionPage
{
    public required Guid ProjectId { get; init; }

    public required Guid BranchId { get; init; }

    public IReadOnlyDictionary<ChatListTurnRef, ChatListTurnAttribution> Turns { get; init; } =
        new Dictionary<ChatListTurnRef, ChatListTurnAttribution>();

    public IReadOnlyDictionary<Guid, ChatListTurnAttribution> Messages { get; init; } =
        new Dictionary<Guid, ChatListTurnAttribution>();

    public IReadOnlyDictionary<string, ChatListTurnAttribution> Activities { get; init; } =
        new Dictionary<string, ChatListTurnAttribution>();

    public IReadOnlyDictionary<ChatListBackgroundRef, ChatListTurnAttribution> BackgroundTasks { get; init; } =
        new Dictionary<ChatListBackgroundRef, ChatListTurnAttribution>();
}

/// <summary>
/// 桌面只读归属来源。**null 只表示能力缺失**（旧 Hub 没有这个查询）：此时列表按未归属展示，
/// 不抛错、不回退到近似推导。请求真正失败或被取消必须抛异常——调用方会保留已确认的映射并按代际处理，
/// 绝不把失败当成「空页/无归属」。实现侧在能力位为 false 时不应发起调用。
/// </summary>
public interface IChatListAttributionSource
{
    Task<ChatListAttributionPage?> GetAsync(Guid projectId, Guid branchId, ChatListAttributionQuery query,
        CancellationToken cancellationToken);
}

/// <summary>
/// 已确认归属的本地缓存。规则只有一条：先确认的归属不被后来的结果覆盖——重连、轮次切换、
/// 迟到历史查询或旧 Hub 降级都不会把已确认的旧轮归属换成新轮的值；冲突只计数，不静默改写。
/// 作用域是当前分支，分支切换或历史清空时整体重置。
/// </summary>
public sealed class ChatListAttributionStore
{
    private readonly Dictionary<ChatListTurnRef, ChatListTurnAttribution> turns = [];
    private readonly Dictionary<Guid, ChatListTurnAttribution> messages = [];
    private readonly Dictionary<string, ChatListTurnAttribution> activities = [];
    private readonly Dictionary<ChatListBackgroundRef, ChatListTurnAttribution> background = [];

    /// <summary>False once a source reported that the connected Hub does not support the query.</summary>
    public bool IsSupported { get; private set; } = true;

    /// <summary>后来结果与已确认归属不一致的次数；值保持先确认的那一条。</summary>
    public int Conflicts { get; private set; }

    /// <summary>因项目/分支范围不符而被整页丢弃的次数。</summary>
    public int RejectedPages { get; private set; }

    public void Reset()
    {
        turns.Clear();
        messages.Clear();
        activities.Clear();
        background.Clear();
        IsSupported = true;
        Conflicts = 0;
        RejectedPages = 0;
    }

    /// <summary>
    /// Applies one page that claims its own scope. A null page means the Hub does not support the query;
    /// a page from another project or branch is dropped whole, so nothing outside the current scope is shown.
    /// </summary>
    public bool ApplyScoped(ChatListAttributionPage? page, Guid projectId, Guid branchId)
    {
        if (page is null)
        {
            IsSupported = false;
            return false;
        }

        if (page.ProjectId != projectId || page.BranchId != branchId)
        {
            RejectedPages++;
            return false;
        }

        Apply(page);
        return true;
    }

    /// <summary>Applies one page; a null page means the Hub does not support the query at all.</summary>
    public void Apply(ChatListAttributionPage? page)
    {
        if (page is null)
        {
            IsSupported = false;
            return;
        }

        IsSupported = true;
        Merge(turns, page.Turns);
        Merge(messages, page.Messages);
        Merge(activities, page.Activities);
        Merge(background, page.BackgroundTasks);
    }

    public ChatListTurnAttribution? ForTurn(ChatListTurnRef reference) =>
        turns.TryGetValue(reference, out var value) ? value : null;

    public ChatListTurnAttribution? ForMessage(Guid messageId) => messages.TryGetValue(messageId, out var value) ? value : null;

    public ChatListTurnAttribution? ForActivity(string activityId) =>
        activities.TryGetValue(activityId, out var value) ? value : null;

    public ChatListTurnAttribution? ForBackground(ChatListBackgroundRef reference) =>
        background.TryGetValue(reference, out var value) ? value : null;

    private void Merge<TKey>(Dictionary<TKey, ChatListTurnAttribution> confirmed,
        IReadOnlyDictionary<TKey, ChatListTurnAttribution> incoming) where TKey : notnull
    {
        foreach (var (key, value) in incoming)
        {
            if (!confirmed.TryGetValue(key, out var existing))
            {
                confirmed[key] = value;
                continue;
            }

            if (!Equals(existing, value)) Conflicts++;
        }
    }
}

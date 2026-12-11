using HarnessHub.Client.Data;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// 列表侧的归属读取入口。**直接复用共享契约**（<see cref="ActivityAttributionQuery"/> /
/// <see cref="ActivityAttributionPage"/> / <see cref="ActivityTurnAttribution"/>），列表不再另造一套同名义 DTO：
/// 缓存与合成夹具都对着同一份真实契约。
/// 实现侧在网关能力位为 false 时不应发起调用；默认接口实现会抛 <see cref="NotSupportedException"/>，
/// 那是能力缺失，不是「空页」。请求真正失败或被取消必须抛异常——调用方保留已确认映射并按代际处理。
/// </summary>
public interface IChatListAttributionSource
{
    Task<ActivityAttributionPage> GetAsync(Guid projectId, Guid branchId, ActivityAttributionQuery query,
        CancellationToken cancellationToken);
}

/// <summary>生产来源：桌面网关上的真实只读查询（<c>IAdminService.GetActivityAttributionsAsync</c>）。</summary>
public sealed class ChatListGatewayAttributionSource(ServiceGateway gateway) : IChatListAttributionSource
{
    public Task<ActivityAttributionPage> GetAsync(Guid projectId, Guid branchId, ActivityAttributionQuery query,
        CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.GetActivityAttributionsAsync(projectId, branchId, query, cancellationToken));
}

/// <summary>
/// 已确认归属的本地缓存，键全部是共享契约里的真实身份：
/// <c>Turns</c> 按 <see cref="ActivityTurnRef"/>（成员 + action，绝不只按 action，否则同一次广播里
/// 不同好友的同一 action 会混成一轮）；<c>Messages</c> 按 MessageId；<c>Activities</c> 按 ActivityId；
/// <c>BackgroundTasks</c> 按 <see cref="ActivityBackgroundRef"/>。
/// 规则只有一条：先确认的归属不被后来的结果覆盖——重连、轮次切换或迟到的历史查询都不会把已确认的旧轮
/// 归属换成新轮的值；冲突只计数，不静默改写。未证实的映射在页里是**省略**，缓存里就是查不到 = 未知。
/// 作用域是当前分支，分支切换或历史清空时整体重置。
/// </summary>
public sealed class ChatListAttributionStore
{
    private readonly Dictionary<ActivityTurnRef, ActivityTurnAttribution> turns = [];
    private readonly Dictionary<Guid, ActivityTurnAttribution> messages = [];
    private readonly Dictionary<string, ActivityTurnAttribution> activities = [];
    private readonly Dictionary<ActivityBackgroundRef, ActivityTurnAttribution> background = [];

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
        Conflicts = 0;
        RejectedPages = 0;
    }

    /// <summary>
    /// Applies one page that carries its own scope. A page from another project or branch is dropped whole,
    /// so nothing outside the current scope is shown.
    /// </summary>
    public bool ApplyScoped(ActivityAttributionPage page, Guid projectId, Guid branchId)
    {
        if (page.ProjectId != projectId || page.BranchId != branchId)
        {
            RejectedPages++;
            return false;
        }

        Apply(page);
        return true;
    }

    public void Apply(ActivityAttributionPage page)
    {
        foreach (var turn in page.Turns) Confirm(turns, new ActivityTurnRef(turn.MembershipId, turn.ActionId), turn);
        foreach (var message in page.Messages) Confirm(messages, message.MessageId, message.Attribution);
        foreach (var activity in page.Activities) Confirm(activities, activity.ActivityId, activity.Attribution);
        foreach (var task in page.BackgroundTasks) Confirm(background, task.BackgroundTask, task.Attribution);
    }

    public ActivityTurnAttribution? ForTurn(ActivityTurnRef reference) =>
        turns.TryGetValue(reference, out var value) ? value : null;

    public ActivityTurnAttribution? ForMessage(Guid messageId) => messages.TryGetValue(messageId, out var value) ? value : null;

    public ActivityTurnAttribution? ForActivity(string activityId) =>
        activities.TryGetValue(activityId, out var value) ? value : null;

    public ActivityTurnAttribution? ForBackground(ActivityBackgroundRef reference) =>
        background.TryGetValue(reference, out var value) ? value : null;

    private void Confirm<TKey>(Dictionary<TKey, ActivityTurnAttribution> confirmed, TKey key, ActivityTurnAttribution value)
        where TKey : notnull
    {
        if (!confirmed.TryGetValue(key, out var existing))
        {
            confirmed[key] = value;
            return;
        }

        if (!Equals(existing, value)) Conflicts++;
    }
}

using HarnessHub.Client.Data;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// 列表侧的页外回复目标读取入口。直接复用共享契约的批量查询（<c>IQueryService.GetMessagesByIdsAsync</c>）；
/// 旧服务没有这个查询时沿用单条 <c>GetMessageAsync</c> 回退。读不到（不可见、别的分支、别的项目）一律是未知，
/// 列表不猜作者，也不把扁平 thread root 当成回复目标。
/// </summary>
public interface IChatListQuoteTargetSource
{
    Task<IReadOnlyList<MessageView>> GetAsync(Guid projectId, IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken);
}

/// <summary>生产来源：桌面网关上的真实只读查询；批量不可用时按单条回退。</summary>
public sealed class ChatListGatewayQuoteTargetSource(ServiceGateway gateway) : IChatListQuoteTargetSource
{
    public async Task<IReadOnlyList<MessageView>> GetAsync(Guid projectId, IReadOnlyList<Guid> messageIds,
        CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0) return [];

        try
        {
            var page = await gateway.QueryAsync(
                (queries, token) => queries.GetMessagesByIdsAsync(projectId, messageIds, token), cancellationToken);
            return page.Items;
        }
        catch (NotSupportedException)
        {
            // 旧服务没有批量查询：沿用单条回退。
        }
        catch (HarnessHubBusinessException exception)
            when (exception.Code is BusinessErrorCodes.UnsupportedCapability or BusinessErrorCodes.UnsupportedContractVersion)
        {
            // 同上：能力或契约版本不支持批量查询。
        }

        var results = new List<MessageView>(messageIds.Count);
        foreach (var id in messageIds)
        {
            try
            {
                results.Add(await gateway.QueryAsync((queries, token) => queries.GetMessageAsync(projectId, id, token), cancellationToken));
            }
            catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
            {
                // 不可见或已不存在：读不到就是读不到，不猜。
            }
        }

        return results;
    }
}

/// <summary>
/// 一个页外回复目标的核实结果。<see cref="IsKnown"/> 为 false 时作者未知，列表只说「未知」，
/// 既不显示作者，也不把它算进「涉及我」。
/// </summary>
public sealed record ChatListQuoteTarget(Guid MessageId, bool IsKnown, bool IsMine, string? AuthorName, string? Body);

/// <summary>
/// 已核实页外回复目标的本地缓存，键是共享契约里的真实 MessageId。
/// 规则只有一条：先确认的结果不被后来的结果覆盖；读不到的目标记为未知并且不再反复问。
/// 作用域是当前分支，分支切换或历史清空时整体重置。
/// </summary>
public sealed class ChatListQuoteTargetStore
{
    private readonly Dictionary<Guid, ChatListQuoteTarget> targets = [];

    public int KnownCount => targets.Values.Count(target => target.IsKnown);

    public int UnknownCount => targets.Values.Count(target => !target.IsKnown);

    public void Reset() => targets.Clear();

    public void Confirm(ChatListQuoteTarget target)
    {
        if (targets.ContainsKey(target.MessageId)) return;
        targets[target.MessageId] = target;
    }

    public ChatListQuoteTarget? For(Guid messageId) => targets.TryGetValue(messageId, out var value) ? value : null;

    /// <summary>True/False when the author was verified; null when nothing is known about this target.</summary>
    public bool? IsMine(Guid messageId) => For(messageId) is { IsKnown: true } target ? target.IsMine : null;
}

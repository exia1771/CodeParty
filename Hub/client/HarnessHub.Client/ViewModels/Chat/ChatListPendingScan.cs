using HarnessHub.Client.Data;
using HarnessHub.Contracts.Interactions;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// 全量「待确认」扫描。state 是读时过滤，所以**空页不代表结束**：必须一路追 <c>NextCursor</c> 到 null
/// 才能声明数字准确；没追完、或某张卡片的分支/可见性无法确定时，结果只能当作部分或未知。
/// 卡片按 <c>InteractionId</c> 去重，并按它自己消息的真实 <c>BranchId</c> 与可见性过滤——不依赖列表当前
/// 筛选，也不依赖已加载的历史页，所以被筛选隐藏或还在历史页外的待办同样能找到。
/// 扫描不改动任何既有接收者与答复操作。
/// </summary>
public sealed class ChatListPendingScan(ServiceGateway gateway, Guid projectId, Func<Guid?> branchId)
{
    /// <summary>安全上限：到达上限即视为未遍历完，结果是部分值。</summary>
    private const int MaxPages = 100;

    private readonly HashSet<Guid> seen = [];
    private readonly List<Guid> confirmed = [];
    private readonly List<InteractionView> confirmedCards = [];

    public bool IsRunning { get; private set; }

    /// <summary>The branch this run actually scanned; null when there was no branch to scan.</summary>
    public Guid? ScannedBranchId { get; private set; }

    /// <summary>True only after the cursor chain ended and every card's branch was verified.</summary>
    public bool IsComplete { get; private set; }

    /// <summary>Verified pending cards of the current branch. Accurate only when <see cref="IsComplete"/>.</summary>
    public int ConfirmedCount { get; private set; }

    /// <summary>Cards whose message branch or visibility could not be determined; they are never guessed in.</summary>
    public int UnverifiedCount { get; private set; }

    public int PagesRead { get; private set; }

    /// <summary>Why the number is not a complete count; null when it is.</summary>
    public string? IncompleteReason { get; private set; }

    public IReadOnlyList<Guid> ConfirmedInteractionIds => confirmed;

    public IReadOnlyList<InteractionView> ConfirmedCards => confirmedCards;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning) return;
        IsRunning = true;
        IsComplete = false;
        IncompleteReason = null;
        ConfirmedCount = 0;
        UnverifiedCount = 0;
        PagesRead = 0;
        ScannedBranchId = null;
        seen.Clear();
        confirmed.Clear();
        confirmedCards.Clear();

        try
        {
            if (branchId() is not { } branch)
            {
                ScannedBranchId = null;
                IncompleteReason = "no-branch";
                return;
            }

            ScannedBranchId = branch;
            string? cursor = null;
            while (true)
            {
                if (++PagesRead > MaxPages)
                {
                    IncompleteReason = "page-cap";
                    return;
                }

                var page = await gateway.QueryAsync(
                    (query, token) => query.GetInteractionsAsync(projectId, "pending", cursor, token), cancellationToken);

                foreach (var card in page.Items)
                {
                    if (!seen.Add(card.InteractionId)) continue;
                    switch (await VerifyBranchAsync(card.MessageId, branch, cancellationToken))
                    {
                        case true:
                            confirmed.Add(card.InteractionId);
                            confirmedCards.Add(card);
                            ConfirmedCount++;
                            break;
                        case false:
                            // 消息属于别的分支：不属于当前分支的列表。
                            break;
                        default:
                            UnverifiedCount++;
                            break;
                    }
                }

                // 空页不是结束：只有 NextCursor 为 null 才算遍历完。
                if (page.NextCursor is null) break;
                cursor = page.NextCursor;
            }

            IsComplete = UnverifiedCount == 0;
            if (!IsComplete) IncompleteReason = "unverified";
        }
        catch (Exception)
        {
            IncompleteReason ??= "read-failed";
        }
        finally
        {
            IsRunning = false;
        }
    }

    /// <summary>True when the card's own message is in this branch, false for another branch, null when unknown.</summary>
    private async Task<bool?> VerifyBranchAsync(Guid messageId, Guid branch, CancellationToken cancellationToken)
    {
        try
        {
            var message = await gateway.QueryAsync(
                (query, token) => query.GetMessageAsync(projectId, messageId, token), cancellationToken);
            // 旧记录没有分支信息：无法判定，按未知处理，不猜。
            return message.BranchId is not { } id ? null : id == branch;
        }
        catch (Exception)
        {
            // 读不到目标消息（不可见或读取失败）：无法判定，按未知处理。
            return null;
        }
    }
}

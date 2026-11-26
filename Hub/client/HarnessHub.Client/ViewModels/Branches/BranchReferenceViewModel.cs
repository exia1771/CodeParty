namespace HarnessHub.Client.ViewModels.Branches;

/// <summary>An @branch chip in the composer (conversation-branches.md §7.1): sent as one of context_branch_ids, never as text.</summary>
public sealed class BranchReferenceViewModel(Guid branchId, string title)
{
    public Guid BranchId { get; } = branchId;

    public string Title { get; } = title;

    public string AccessibleName => $"引用会话分支：{Title}。Delete 或 Backspace 移除";

    public string ToolTip => $"引用会话分支「{Title}」\n好友处理这条消息时会读取该分支截至现在的公开聊天记录，仅作背景参考";
}

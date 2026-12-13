namespace HarnessHub.Domain;

/// <summary>
/// One chat timeline of a project (docs/contracts/conversation-branches.md §2). Exactly one branch per
/// project is active; every message belongs to the branch that was active when it was written.
/// </summary>
public sealed class ConversationBranch
{
    public const int AutoTitleMaxLength = 40;

    private ConversationBranch() { }

    public Guid BranchId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid? SideQuestionSourceBranchId { get; private set; }
    public Guid? SideQuestionSourceMessageId { get; private set; }
    public Guid? SideQuestionRecipientAgentId { get; private set; }

    public bool IsSideQuestion => SideQuestionSourceBranchId.HasValue || SideQuestionSourceMessageId.HasValue;

    public bool HasCommittedMessages => LastMessageAt is not null || MessageCount > 0;

    /// <summary>1 for the initial branch, then creation order within the project; never reused.</summary>
    public int Ordinal { get; private set; }
    public string? CustomTitle { get; private set; }
    public string? AutoTitle { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedByPrincipalId { get; private set; } = string.Empty;
    public DateTimeOffset ActivatedAt { get; private set; }
    public DateTimeOffset? LastMessageAt { get; private set; }
    public int MessageCount { get; private set; }
    /// <summary>Messages created at or before this project event sequence are hidden from this branch.</summary>
    public long HistoryClearedAfterSeq { get; private set; }
    public int Version { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }
    public bool NotifyUnmentionedMembers { get; private set; }
    public string? WorkspacePath { get; private set; }
    /// <summary>Null retains the initial workspace_write baseline; a desktop selection is durable.</summary>
    public string? DefaultPermissionMode { get; private set; }
    public long PermissionSettingsVersion { get; private set; }

    public void SetDefaultPermissionMode(string mode)
    {
        DefaultPermissionMode = mode;
        TouchPermissionSettings();
    }

    public void TouchPermissionSettings() => PermissionSettingsVersion = checked(PermissionSettingsVersion + 1);

    public string Title => CustomTitle ?? AutoTitle ?? $"会话 {Ordinal}";

    public DateTimeOffset LastActiveAt => LastMessageAt is { } last && last > ActivatedAt ? last : ActivatedAt;

    public static ConversationBranch Create(Guid branchId, Guid projectId, int ordinal, string? customTitle,
        string createdByPrincipalId, DateTimeOffset now, Guid? sideQuestionSourceBranchId = null,
        Guid? sideQuestionSourceMessageId = null, Guid? sideQuestionRecipientAgentId = null) => new()
    {
        BranchId = branchId,
        ProjectId = projectId,
        SideQuestionSourceBranchId = sideQuestionSourceBranchId,
        SideQuestionSourceMessageId = sideQuestionSourceMessageId,
        SideQuestionRecipientAgentId = sideQuestionRecipientAgentId,
        Ordinal = ordinal,
        CustomTitle = customTitle,
        CreatedAt = now,
        CreatedByPrincipalId = createdByPrincipalId,
        ActivatedAt = now,
        Version = 1
    };

    public void SelectSideQuestionRecipient(Guid agentId) => SideQuestionRecipientAgentId ??= agentId;

    public void Activate(DateTimeOffset now) => ActivatedAt = now;

    /// <summary>Counts a new message; the first top-level text message with a visible first line names the branch once.</summary>
    public void RecordMessage(Message message, DateTimeOffset now)
    {
        message.PlaceInBranch(BranchId);
        MessageCount = checked(MessageCount + 1);
        LastMessageAt = LastMessageAt is { } last && last > now ? last : now;
        if (AutoTitle is null && message.ParentMessageId is null && message.Kind == "text")
            AutoTitle = DeriveAutoTitle(message.Body, skipLeadingQuote: IsSideQuestion);
    }

    /// <summary>Migration/startup backfill of the initial branch's automatic title; never replaces an existing one.</summary>
    public bool BackfillAutoTitle(string body)
    {
        if (AutoTitle is not null) return false;
        AutoTitle = DeriveAutoTitle(body, skipLeadingQuote: IsSideQuestion);
        return AutoTitle is not null;
    }

    public void Rename(string? customTitle)
    {
        CustomTitle = customTitle;
        Version = checked(Version + 1);
    }

    public bool SetNotifyUnmentionedMembers(bool enabled)
    {
        if (enabled == NotifyUnmentionedMembers) return false;
        NotifyUnmentionedMembers = enabled;
        Version = checked(Version + 1);
        return true;
    }

    public void SetWorkspacePath(string? path)
    {
        WorkspacePath = path;
        Version = checked(Version + 1);
    }

    public void Delete(DateTimeOffset now)
    {
        DeletedAt = now;
        Version = checked(Version + 1);
    }

    public void ClearHistory(long afterSeq)
    {
        HistoryClearedAfterSeq = afterSeq;
        MessageCount = 0;
        Version = checked(Version + 1);
    }

    /// <summary>First non-blank line, whitespace runs collapsed, at most 40 UTF-16 units without splitting a surrogate pair.</summary>
    public static string? DeriveAutoTitle(string? body, bool skipLeadingQuote = false)
    {
        if (string.IsNullOrEmpty(body)) return null;
        foreach (var rawLine in body.Split('\n'))
        {
            if (skipLeadingQuote && rawLine.TrimStart().StartsWith('>')) continue;
            var builder = new System.Text.StringBuilder();
            var pendingSpace = false;
            foreach (var character in rawLine)
            {
                if (char.IsWhiteSpace(character) || char.IsControl(character))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }
                if (pendingSpace) builder.Append(' ');
                pendingSpace = false;
                builder.Append(character);
            }
            if (builder.Length == 0) continue;
            var text = builder.ToString();
            if (text.Length <= AutoTitleMaxLength) return text;
            var end = AutoTitleMaxLength;
            if (char.IsHighSurrogate(text[end - 1])) end--;
            return text[..end];
        }
        return null;
    }
}

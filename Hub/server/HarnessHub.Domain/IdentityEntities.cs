namespace HarnessHub.Domain;

public sealed class Team
{
    private Team()
    {
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>How friends address the local user ("@name"); null when unset. Always normalized.</summary>
    public string? UserCallName { get; private set; }

    /// <summary>Maximum length of <see cref="UserCallName"/> after trimming.</summary>
    public const int MaxUserCallNameLength = 24;

    public static Team Create(Guid id, string name, DateTimeOffset createdAt)
    {
        return new Team
        {
            Id = id,
            Name = name,
            CreatedAt = createdAt
        };
    }

    /// <summary>
    /// Trims the requested call name; empty or whitespace means unset (null). A valid name is at most
    /// <see cref="MaxUserCallNameLength"/> characters and contains no '@', line break or control character.
    /// </summary>
    public static bool TryNormalizeUserCallName(string? value, out string? normalized)
    {
        normalized = null;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        if (trimmed.Length > MaxUserCallNameLength ||
            trimmed.Any(c => c == '@' || char.IsControl(c) || c is '\u2028' or '\u2029'))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    /// <summary>Sets the call name; returns false when nothing changed.</summary>
    public bool SetUserCallName(string? value)
    {
        if (!TryNormalizeUserCallName(value, out var normalized))
        {
            throw new ArgumentException("The call name is not valid.", nameof(value));
        }

        if (string.Equals(UserCallName, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        UserCallName = normalized;
        return true;
    }
}

public sealed class Project
{
    private Project()
    {
    }

    public Guid Id { get; private set; }

    public Guid TeamId { get; private set; }

    public string Name { get; private set; } = string.Empty;

    /// <summary>group or direct; enforced by the creation path, not only by a database check.</summary>
    public string ConversationKind { get; private set; } = "group";

    /// <summary>The fixed friend of a direct conversation; null for an ordinary group.</summary>
    public Guid? DirectAgentId { get; private set; }

    public Guid? GroupProjectId { get; private set; }
    public Guid? RootTaskId { get; private set; }
    public string? TaskDescription { get; private set; }
    public string? TaskHistory { get; private set; }
    public bool TaskDirectoryUnavailable { get; private set; }
    public DateTimeOffset? TaskArchivedAt { get; private set; }
    public bool IsTaskConversation => ConversationKind == "task";

    public string? Repository { get; private set; }

    public string? DefaultBranch { get; private set; }

    /// <summary>
    /// Custom group avatar reference (<c>avatar:&lt;hash&gt;.png</c>); null means the desktop draws the
    /// montage of member avatars. Only ordinary groups may set one.
    /// </summary>
    public string? AvatarRef { get; private set; }

    public bool DispatchPaused { get; private set; }

    /// <summary>Compatibility mirror of the primary branch's setting for legacy project readers.</summary>
    public bool NotifyUnmentionedMembers { get; private set; }

    /// <summary>branch-sessions.md §6.3: background branch sessions idle this long are closed (5–30, default 30).</summary>
    public int IdleCloseMinutes { get; private set; } = 30;

    /// <summary>not_required or required: whether a claim needs an approved execution approval.</summary>
    public string ExecutionApproval { get; private set; } = DefaultExecutionApproval;

    /// <summary>flexible or independent: what a completion needs from reviews.</summary>
    public string ReviewPolicy { get; private set; } = DefaultReviewPolicy;

    public bool AllowHarnessAcceptanceRequests { get; private set; } = true;

    public bool SwitchHarnessOnBranchView { get; private set; }

    public bool ReceiversLocked { get; private set; }

    public int Version { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>
    /// Set when the desktop user deletes the conversation. An archived project keeps its history
    /// but is invisible to every read and write except restore and the archived list.
    /// </summary>
    public DateTimeOffset? ArchivedAt { get; private set; }

    /// <summary>Desktop list ordering only; pinning never changes <see cref="Version"/>.</summary>
    public DateTimeOffset? PinnedAt { get; private set; }

    /// <summary>
    /// When the desktop user removed the entry from the conversation list. Desktop list state
    /// only: messages, members and connector access are untouched, and no version change.
    /// </summary>
    public DateTimeOffset? HiddenAt { get; private set; }

    /// <summary>The primary branch. Guid.Empty represents a project without a conversation branch.</summary>
    public Guid ActiveBranchId { get; private set; }

    public bool HasActiveBranch => ActiveBranchId != Guid.Empty;

    /// <summary>Incremented by every branch create or switch; the desktop's compare-and-set token.</summary>
    public long BranchRevision { get; private set; }

    private readonly List<ConversationBranch> branches = new();

    /// <summary>Only the initial branch of a project created in this unit of work (EF inserts it with the project); never a full list.</summary>
    public IReadOnlyCollection<ConversationBranch> Branches => branches;

    public bool IsDirect => DirectAgentId is not null;

    /// <summary>Adds an active conversation with ordinal 1 in the project creation transaction.</summary>
    private Project WithInitialBranch()
    {
        var branch = ConversationBranch.Create(Guid.NewGuid(), Id, 1, null, "system", CreatedAt);
        branches.Add(branch);
        ActiveBranchId = branch.BranchId;
        BranchRevision = 1;
        return this;
    }

    public void ActivateBranch(ConversationBranch branch)
    {
        ActiveBranchId = branch.BranchId;
        BranchRevision = checked(BranchRevision + 1);
        Version = checked(Version + 1);
        if (!IsDirect)
        {
            // A legacy project settings write must not carry over to a different primary branch.
            NotifyUnmentionedMembers = branch.NotifyUnmentionedMembers;
        }
    }

    public void ClearActiveBranch()
    {
        ActiveBranchId = Guid.Empty;
        AdvanceBranchRevision();
        Version = checked(Version + 1);
    }

    /// <summary>Branch-list changes that do not replace the active conversation or native workspace.</summary>
    public void AdvanceBranchRevision() => BranchRevision = checked(BranchRevision + 1);

    /// <summary>Bumps context version when route receiver ownership changes so switched-back receivers re-sync cleanly.</summary>
    public void TouchVersion() => Version = checked(Version + 1);

    public bool IsArchived => ArchivedAt is not null;

    /// <summary>New groups and every direct conversation. Rows from before the policies existed are migrated to independent.</summary>
    public const string DefaultExecutionApproval = "not_required";

    public const string DefaultReviewPolicy = "flexible";

    public static Project Create(Guid id, Guid teamId, string name, string? repository, string? defaultBranch, DateTimeOffset createdAt,
        bool receiversLocked = false, bool deferInitialBranch = false)
    {
        var project = new Project
        {
            Id = id,
            TeamId = teamId,
            Name = name,
            ConversationKind = "group",
            Repository = repository,
            DefaultBranch = defaultBranch,
            ReceiversLocked = receiversLocked,
            DispatchPaused = false,
            ExecutionApproval = DefaultExecutionApproval,
            ReviewPolicy = DefaultReviewPolicy,
            Version = 1,
            CreatedAt = createdAt
        };
        return deferInitialBranch ? project : project.WithInitialBranch();
    }

    /// <summary>One direct conversation per (team, friend); the database also keeps a unique index.</summary>
    public static Project CreateDirect(Guid id, Guid teamId, string name, Guid directAgentId, DateTimeOffset createdAt)
    {
        return new Project
        {
            Id = id,
            TeamId = teamId,
            Name = name,
            ConversationKind = "direct",
            DirectAgentId = directAgentId,
            Repository = null,
            DefaultBranch = null,
            DispatchPaused = false,
            ExecutionApproval = DefaultExecutionApproval,
            ReviewPolicy = DefaultReviewPolicy,
            Version = 1,
            CreatedAt = createdAt
        }.WithInitialBranch();
    }

    public void SetDispatchPaused(bool paused)
    {
        DispatchPaused = paused;
        Version++;
    }

    public static Project CreateTaskConversation(Guid id, Project group, Guid rootTaskId, string title,
        string description, string workspace, DateTimeOffset createdAt)
    {
        var project = Create(id, group.TeamId, title.Length > 80 ? title[..80] : title, workspace, group.DefaultBranch, createdAt);
        project.ConversationKind = "task";
        project.GroupProjectId = group.Id;
        project.RootTaskId = rootTaskId;
        project.TaskDescription = description;
        project.ExecutionApproval = group.ExecutionApproval;
        project.ReviewPolicy = group.ReviewPolicy;
        project.AllowHarnessAcceptanceRequests = group.AllowHarnessAcceptanceRequests;
        return project;
    }

    public void SetTaskDirectoryUnavailable(bool unavailable)
    {
        if (TaskDirectoryUnavailable == unavailable) return;
        TaskDirectoryUnavailable = unavailable;
        Version++;
    }

    public void SetTaskHistory(string history) => TaskHistory = history;

    public void ArchiveTaskConversation(DateTimeOffset now)
    {
        if (TaskArchivedAt is not null) return;
        TaskArchivedAt = now;
        Version++;
    }

    public void Archive(DateTimeOffset now)
    {
        if (ArchivedAt is not null)
        {
            return;
        }

        ArchivedAt = now;
        Version++;
    }

    public void Restore()
    {
        if (ArchivedAt is null)
        {
            return;
        }

        ArchivedAt = null;
        Version++;
    }

    /// <summary>
    /// Pinning again keeps the original time, so repeated pins do not reorder the list.
    /// A pinned entry is visible by definition, so pinning also unhides.
    /// </summary>
    public void SetPinned(bool pinned, DateTimeOffset now)
    {
        PinnedAt = pinned ? PinnedAt ?? now : null;
        if (pinned)
        {
            HiddenAt = null;
        }
    }

    /// <summary>Hiding stamps the time (the desktop shows the entry again after newer activity) and unpins.</summary>
    public void SetHidden(bool hidden, DateTimeOffset now)
    {
        HiddenAt = hidden ? now : null;
        if (hidden)
        {
            PinnedAt = null;
        }
    }

    /// <summary>
    /// Applies only supplied fields. A null value means "leave unchanged"; an empty string
    /// clears the optional repository / branch. The version increments once per changed call.
    /// Policy values are validated by the caller.
    /// </summary>
    public bool UpdateDetails(
        string? name,
        string? repository,
        string? defaultBranch,
        string? executionApproval = null,
        string? reviewPolicy = null,
        bool? notifyUnmentionedMembers = null,
        bool? allowHarnessAcceptanceRequests = null,
        bool? switchHarnessOnBranchView = null,
        int? idleCloseMinutes = null,
        string? avatarRef = null)
    {
        var changed = false;
        if (idleCloseMinutes is { } idle && idle != IdleCloseMinutes)
        {
            IdleCloseMinutes = idle;
            changed = true;
        }
        if (switchHarnessOnBranchView is { } switchHarness && switchHarness != SwitchHarnessOnBranchView)
        {
            SwitchHarnessOnBranchView = switchHarness;
            changed = true;
        }
        if (allowHarnessAcceptanceRequests is { } allow && allow != AllowHarnessAcceptanceRequests)
        {
            AllowHarnessAcceptanceRequests = allow;
            changed = true;
        }
        if (notifyUnmentionedMembers is { } notify && notify != NotifyUnmentionedMembers)
        {
            NotifyUnmentionedMembers = notify;
            changed = true;
        }

        if (executionApproval is not null && !string.Equals(executionApproval, ExecutionApproval, StringComparison.Ordinal))
        {
            ExecutionApproval = executionApproval;
            changed = true;
        }

        if (reviewPolicy is not null && !string.Equals(reviewPolicy, ReviewPolicy, StringComparison.Ordinal))
        {
            ReviewPolicy = reviewPolicy;
            changed = true;
        }

        if (name is not null && !string.Equals(name, Name, StringComparison.Ordinal))
        {
            Name = name;
            changed = true;
        }

        if (repository is not null)
        {
            var value = string.IsNullOrWhiteSpace(repository) ? null : repository;
            if (!string.Equals(value, Repository, StringComparison.Ordinal))
            {
                Repository = value;
                changed = true;
            }
        }

        if (defaultBranch is not null)
        {
            var value = string.IsNullOrWhiteSpace(defaultBranch) ? null : defaultBranch;
            if (!string.Equals(value, DefaultBranch, StringComparison.Ordinal))
            {
                DefaultBranch = value;
                changed = true;
            }
        }

        if (avatarRef is not null)
        {
            var value = string.IsNullOrWhiteSpace(avatarRef) ? null : avatarRef;
            if (!string.Equals(value, AvatarRef, StringComparison.Ordinal))
            {
                AvatarRef = value;
                changed = true;
            }
        }

        if (changed)
        {
            Version++;
        }

        return changed;
    }
}

public sealed class Agent
{
    private Agent()
    {
    }

    public Guid Id { get; private set; }

    public Guid TeamId { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public string Role { get; private set; } = string.Empty;

    /// <summary>Snapshot of the role display name when assigned; null for no role or legacy pre-copy deleted roles.</summary>
    public string? RoleDisplayName { get; private set; }

    /// <summary>Copied role prompt captured when a role is assigned; injected when creating new sessions.</summary>
    public string RolePrompt { get; private set; } = string.Empty;

    /// <summary>Snapshot of the role version when assigned; 0 when no role snapshot is present.</summary>
    public int RoleVersion { get; private set; }

    public bool HasRoleSnapshot =>
        !string.IsNullOrEmpty(Role) &&
        (!string.IsNullOrEmpty(RolePrompt) || RoleDisplayName is not null || RoleVersion > 0);

    public string Responsibilities { get; private set; } = string.Empty;

    public string? AvatarRef { get; private set; }

    public List<string> Permissions { get; private set; } = new();

    public bool Archived { get; private set; }

    /// <summary>The friend's 显示思考过程 switch: when false, receivers.thoughts is refused (stored ones stay).</summary>
    public bool ShowThoughts { get; private set; } = true;

    public Guid? DefaultConnectorId { get; private set; }

    public int Version { get; private set; }

    public static Agent Create(
        Guid id,
        Guid teamId,
        string name,
        string role,
        string responsibilities,
        string? avatarRef,
        IEnumerable<string> permissions,
        string? roleDisplayName = null,
        string? rolePrompt = null,
        int roleVersion = 0)
    {
        return new Agent
        {
            Id = id,
            TeamId = teamId,
            Name = name,
            Role = role,
            RoleDisplayName = string.IsNullOrEmpty(role) ? null : roleDisplayName,
            RolePrompt = string.IsNullOrEmpty(role) ? string.Empty : (rolePrompt ?? string.Empty),
            RoleVersion = string.IsNullOrEmpty(role) ? 0 : roleVersion,
            Responsibilities = responsibilities,
            AvatarRef = avatarRef,
            Permissions = permissions.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList(),
            Archived = false,
            ShowThoughts = true,
            Version = 1
        };
    }

    public bool HasPermission(string permission) => Permissions.Contains(permission, StringComparer.Ordinal);

    /// <summary>
    /// Applies supplied profile fields. Null means "leave unchanged"; empty strings clear the
    /// optional responsibilities / avatar. The version increments once for a changed call.
    /// </summary>
    public bool UpdateProfile(
        string? name,
        string? role,
        string? responsibilities,
        string? avatarRef,
        bool? showThoughts = null,
        string? roleDisplayName = null,
        string? rolePrompt = null,
        int? roleVersion = null)
    {
        var changed = false;
        if (showThoughts is not null && showThoughts.Value != ShowThoughts)
        {
            ShowThoughts = showThoughts.Value;
            changed = true;
        }

        if (name is not null && !string.Equals(name, Name, StringComparison.Ordinal))
        {
            Name = name;
            changed = true;
        }

        if (role is not null)
        {
            var nextDisplayName = role.Length == 0 ? null : roleDisplayName;
            var nextPrompt = role.Length == 0 ? string.Empty : (rolePrompt ?? string.Empty);
            var nextVersion = role.Length == 0 ? 0 : (roleVersion ?? 0);
            if (!string.Equals(role, Role, StringComparison.Ordinal) ||
                !string.Equals(nextDisplayName, RoleDisplayName, StringComparison.Ordinal) ||
                !string.Equals(nextPrompt, RolePrompt, StringComparison.Ordinal) ||
                nextVersion != RoleVersion)
            {
                Role = role;
                RoleDisplayName = nextDisplayName;
                RolePrompt = nextPrompt;
                RoleVersion = nextVersion;
                changed = true;
            }
        }

        if (responsibilities is not null && !string.Equals(responsibilities, Responsibilities, StringComparison.Ordinal))
        {
            Responsibilities = responsibilities;
            changed = true;
        }

        if (avatarRef is not null)
        {
            var value = string.IsNullOrWhiteSpace(avatarRef) ? null : avatarRef;
            if (!string.Equals(value, AvatarRef, StringComparison.Ordinal))
            {
                AvatarRef = value;
                changed = true;
            }
        }

        if (changed)
        {
            Version++;
        }

        return changed;
    }

    public void SetPermissions(IEnumerable<string> permissions)
    {
        Permissions = permissions.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Version++;
    }

    public void SetArchived(bool archived)
    {
        Archived = archived;
        Version++;
    }

    public bool SetDefaultConnector(Guid? connectorId)
    {
        if (DefaultConnectorId == connectorId)
        {
            return false;
        }

        DefaultConnectorId = connectorId;
        Version++;
        return true;
    }
}

public sealed class Connector
{
    private Connector()
    {
    }

    public Guid Id { get; private set; }

    public Guid AgentId { get; private set; }

    public List<Guid> ProjectAllowlist { get; private set; } = new();

    public string EntryType { get; private set; } = string.Empty;

    public List<string> Capabilities { get; private set; } = new();

    public string? HarnessName { get; private set; }

    public string? HarnessVersion { get; private set; }

    public string? DisplayName { get; private set; }

    public string? LocalWorkspaceRoot { get; private set; }

    public DateTimeOffset? LastSeenAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public static Connector Create(
        Guid id,
        Guid agentId,
        string entryType,
        IEnumerable<string> capabilities,
        IEnumerable<Guid> projectAllowlist,
        string? harnessName,
        string? harnessVersion,
        string? displayName = null,
        string? localWorkspaceRoot = null)
    {
        return new Connector
        {
            Id = id,
            AgentId = agentId,
            EntryType = entryType,
            Capabilities = capabilities.Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList(),
            ProjectAllowlist = projectAllowlist.Distinct().OrderBy(p => p).ToList(),
            HarnessName = harnessName,
            HarnessVersion = harnessVersion,
            DisplayName = displayName,
            LocalWorkspaceRoot = localWorkspaceRoot
        };
    }

    public bool IsActive => RevokedAt is null;

    public bool CanAccess(Guid projectId) => IsActive && ProjectAllowlist.Contains(projectId);

    public void Revoke(DateTimeOffset at)
    {
        RevokedAt ??= at;
    }

    public void Touch(DateTimeOffset at)
    {
        LastSeenAt = at;
    }

    public bool AddProject(Guid projectId)
    {
        if (ProjectAllowlist.Contains(projectId))
        {
            return false;
        }

        ProjectAllowlist.Add(projectId);
        ProjectAllowlist.Sort();
        return true;
    }

    public bool RemoveProject(Guid projectId)
    {
        return ProjectAllowlist.Remove(projectId);
    }
}

public sealed class AccessToken
{
    private AccessToken()
    {
    }

    public Guid Id { get; private set; }

    public Guid ConnectorId { get; private set; }

    public string TokenDigest { get; private set; } = string.Empty;

    public DateTimeOffset? ExpiresAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public static AccessToken Create(Guid id, Guid connectorId, string tokenDigest, DateTimeOffset? expiresAt)
    {
        return new AccessToken
        {
            Id = id,
            ConnectorId = connectorId,
            TokenDigest = tokenDigest,
            ExpiresAt = expiresAt
        };
    }

    public bool IsUsable(DateTimeOffset now) => RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);

    public void Revoke(DateTimeOffset at)
    {
        RevokedAt ??= at;
    }
}

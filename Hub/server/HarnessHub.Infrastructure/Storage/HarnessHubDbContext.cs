using System.Globalization;
using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HarnessHub.Infrastructure.Storage;

public sealed class HarnessHubDbContext : DbContext
{
    public HarnessHubDbContext(DbContextOptions<HarnessHubDbContext> options)
        : base(options)
    {
    }

    public DbSet<Team> Teams => Set<Team>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();

    public DbSet<ParticipationReceipt> ParticipationReceipts => Set<ParticipationReceipt>();

    public DbSet<Agent> Agents => Set<Agent>();

    public DbSet<TeamRole> TeamRoles => Set<TeamRole>();

    public DbSet<Connector> Connectors => Set<Connector>();

    public DbSet<AccessToken> AccessTokens => Set<AccessToken>();

    public DbSet<ReceiverCredential> ReceiverCredentials => Set<ReceiverCredential>();

    public DbSet<DiscoveredReceiver> DiscoveredReceivers => Set<DiscoveredReceiver>();

    public DbSet<Message> Messages => Set<Message>();

    public DbSet<ConversationBranch> ConversationBranches => Set<ConversationBranch>();
    public DbSet<BranchPermissionOverride> BranchPermissionOverrides => Set<BranchPermissionOverride>();

    public DbSet<Interaction> Interactions => Set<Interaction>();

    public DbSet<TaskProposal> TaskProposals => Set<TaskProposal>();

    public DbSet<ExecutionApproval> ExecutionApprovals => Set<ExecutionApproval>();

    public DbSet<TaskItem> Tasks => Set<TaskItem>();

    public DbSet<TaskDependency> TaskDependencies => Set<TaskDependency>();

    public DbSet<TaskWait> TaskWaits => Set<TaskWait>();

    public DbSet<Run> Runs => Set<Run>();

    public DbSet<Handoff> Handoffs => Set<Handoff>();

    public DbSet<Artifact> Artifacts => Set<Artifact>();

    public DbSet<Review> Reviews => Set<Review>();

    public DbSet<ExecutionSpan> ExecutionSpans => Set<ExecutionSpan>();

    public DbSet<TelemetryReport> TelemetryReports => Set<TelemetryReport>();

    public DbSet<UsageGroup> UsageGroups => Set<UsageGroup>();

    public DbSet<EventRecord> Events => Set<EventRecord>();

    public DbSet<InboxEntry> Inbox => Set<InboxEntry>();

    public DbSet<CommandRecord> Commands => Set<CommandRecord>();

    public DbSet<ResourceClaim> ResourceClaims => Set<ResourceClaim>();

    public DbSet<ReceiverLease> ReceiverLeases => Set<ReceiverLease>();

    public DbSet<ReceiverReport> ReceiverReports => Set<ReceiverReport>();
    public DbSet<ReceiverTurnStop> ReceiverTurnStops => Set<ReceiverTurnStop>();
    public DbSet<ReceiverEventFailure> ReceiverEventFailures => Set<ReceiverEventFailure>();

    public DbSet<ReceiverWorkState> ReceiverWork => Set<ReceiverWorkState>();
    public DbSet<TimelineActivityRecord> TimelineActivities => Set<TimelineActivityRecord>();

    public DbSet<ChatActivityTurnRecord> ChatActivityTurns => Set<ChatActivityTurnRecord>();

    public DbSet<ReceiverBackgroundTaskRecord> ReceiverBackgroundTasks => Set<ReceiverBackgroundTaskRecord>();

    public DbSet<SessionTaskRecord> SessionTasks => Set<SessionTaskRecord>();

    public DbSet<BranchSession> BranchSessions => Set<BranchSession>();

    public DbSet<MemberConnectorWorkspace> MemberConnectorWorkspaces => Set<MemberConnectorWorkspace>();

    public DbSet<BranchRouteModelSetting> BranchRouteModelSettings => Set<BranchRouteModelSetting>();

    public DbSet<ReceiverModelSettings> ReceiverModelSettings => Set<ReceiverModelSettings>();

    public DbSet<ReceiverExtensionCatalogState> ReceiverExtensionCatalogs => Set<ReceiverExtensionCatalogState>();

    public DbSet<SharedMcp> SharedMcps => Set<SharedMcp>();
    public DbSet<SharedSkill> SharedSkills => Set<SharedSkill>();
    public DbSet<SharedSkillFile> SharedSkillFiles => Set<SharedSkillFile>();
    public DbSet<DecisionProviderRecord> DecisionProviders => Set<DecisionProviderRecord>();
    public DbSet<DecisionTenantSettings> DecisionSettings => Set<DecisionTenantSettings>();
    public DbSet<DecisionPresetRecord> DecisionPresets => Set<DecisionPresetRecord>();
    public DbSet<DecisionProjectRulesRecord> DecisionProjectRules => Set<DecisionProjectRulesRecord>();
    public DbSet<KeyVaultEntry> KeyVaultEntries => Set<KeyVaultEntry>();
    public DbSet<KeyVaultSecretField> KeyVaultSecretFields => Set<KeyVaultSecretField>();
    public DbSet<KeyVaultGrant> KeyVaultGrants => Set<KeyVaultGrant>();
    public DbSet<KeyVaultUsageLog> KeyVaultUsageLogs => Set<KeyVaultUsageLog>();
    public DbSet<KeyVaultAuditLog> KeyVaultAuditLogs => Set<KeyVaultAuditLog>();

    public DbSet<ReceiverCostScopeState> ReceiverCostScopes => Set<ReceiverCostScopeState>();
    public DbSet<ReceiverRequestUsageState> ReceiverRequestUsage => Set<ReceiverRequestUsageState>();
    public DbSet<ReceiverUsageEntryState> ReceiverUsageEntries => Set<ReceiverUsageEntryState>();
    public DbSet<FriendCloneState> FriendClones => Set<FriendCloneState>();
    public DbSet<FriendCloneName> FriendCloneNames => Set<FriendCloneName>();
    public DbSet<ReceiverQuotaState> ReceiverQuotaStates => Set<ReceiverQuotaState>();

    public DbSet<HubInstance> HubInstances => Set<HubInstance>();

    public DbSet<MessageThought> MessageThoughts => Set<MessageThought>();

    public DbSet<MessageAttachment> MessageAttachments => Set<MessageAttachment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(HarnessHubDbContext).Assembly);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Guid>().HaveConversion<GuidToStringConverter>();
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTimestampConverter>();
        configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<NullableUtcTimestampConverter>();

        configurationBuilder.Properties<TaskState>().HaveConversion<EnumToStringConverter<TaskState>>();
        configurationBuilder.Properties<RunState>().HaveConversion<EnumToStringConverter<RunState>>();
        configurationBuilder.Properties<WaitStatus>().HaveConversion<EnumToStringConverter<WaitStatus>>();
        configurationBuilder.Properties<HandoffState>().HaveConversion<EnumToStringConverter<HandoffState>>();
        configurationBuilder.Properties<ReviewState>().HaveConversion<EnumToStringConverter<ReviewState>>();
        configurationBuilder.Properties<ReviewVerdict>().HaveConversion<EnumToStringConverter<ReviewVerdict>>();
        configurationBuilder.Properties<SpanKind>().HaveConversion<EnumToStringConverter<SpanKind>>();
        configurationBuilder.Properties<ConfirmationSource>().HaveConversion<EnumToStringConverter<ConfirmationSource>>();
    }
}

public sealed class UtcTimestampConverter : ValueConverter<DateTimeOffset, string>
{
    public UtcTimestampConverter()
        : base(value => Format(value), text => Parse(text))
    {
    }

    internal static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal static DateTimeOffset Parse(string text) =>
        DateTimeOffset.ParseExact(
            text,
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}

public sealed class NullableUtcTimestampConverter : ValueConverter<DateTimeOffset?, string?>
{
    public NullableUtcTimestampConverter()
        : base(
            value => value == null ? null : UtcTimestampConverter.Format(value.Value),
            text => string.IsNullOrEmpty(text) ? null : UtcTimestampConverter.Parse(text))
    {
    }
}

using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

/// <summary>conversation-branches.md §2 and §12.</summary>
internal sealed class ConversationBranchConfiguration : IEntityTypeConfiguration<ConversationBranch>
{
    public void Configure(EntityTypeBuilder<ConversationBranch> builder)
    {
        builder.ToTable("conversation_branches", table =>
        {
            table.HasCheckConstraint("ck_conversation_branches_ordinal", "ordinal >= 1");
            table.HasCheckConstraint("ck_conversation_branches_message_count", "message_count >= 0");
            table.HasCheckConstraint("ck_conversation_branches_history_cleared", "history_cleared_after_seq >= 0");
            table.HasCheckConstraint("ck_conversation_branches_version", "version >= 1");
        });
        builder.HasKey(item => item.BranchId);
        builder.Property(item => item.BranchId).HasColumnName("branch_id");
        builder.Property(item => item.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(item => item.SideQuestionSourceBranchId).HasColumnName("side_question_source_branch_id");
        builder.Property(item => item.SideQuestionSourceMessageId).HasColumnName("side_question_source_message_id");
        builder.Property(item => item.SideQuestionRecipientAgentId).HasColumnName("side_question_recipient_agent_id");
        builder.Property(item => item.Ordinal).HasColumnName("ordinal").IsRequired();
        builder.Property(item => item.DefaultPermissionMode).HasColumnName("default_permission_mode").HasMaxLength(24);
        builder.Property(item => item.PermissionSettingsVersion).HasColumnName("permission_settings_version");
        builder.Property(item => item.CustomTitle).HasColumnName("custom_title").HasMaxLength(60);
        builder.Property(item => item.AutoTitle).HasColumnName("auto_title").HasMaxLength(40);
        builder.Property(item => item.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(item => item.CreatedByPrincipalId).HasColumnName("created_by_principal_id").HasMaxLength(128).IsRequired();
        builder.Property(item => item.ActivatedAt).HasColumnName("activated_at").IsRequired();
        builder.Property(item => item.LastMessageAt).HasColumnName("last_message_at");
        builder.Property(item => item.MessageCount).HasColumnName("message_count").IsRequired();
        builder.Property(item => item.HistoryClearedAfterSeq).HasColumnName("history_cleared_after_seq").HasDefaultValue(0L).IsRequired();
        builder.Property(item => item.Version).HasColumnName("version").IsRequired();
        builder.Property(item => item.DeletedAt).HasColumnName("deleted_at");
        builder.Property(item => item.NotifyUnmentionedMembers).HasColumnName("notify_unmentioned_members").HasDefaultValue(false).IsRequired();
        builder.Property(item => item.WorkspacePath).HasColumnName("workspace_path").HasMaxLength(500);
        builder.Ignore(item => item.Title);
        builder.Ignore(item => item.LastActiveAt);
        builder.HasIndex(item => new { item.ProjectId, item.Ordinal }).IsUnique();
    }
}

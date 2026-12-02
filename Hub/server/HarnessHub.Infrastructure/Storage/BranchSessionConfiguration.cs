using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class BranchSessionConfiguration : IEntityTypeConfiguration<BranchSession>
{
    public void Configure(EntityTypeBuilder<BranchSession> builder)
    {
        builder.ToTable("branch_sessions", table =>
            table.HasCheckConstraint("ck_branch_sessions_generation", "session_generation >= 0"));
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(item => item.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(item => item.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(item => item.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(item => item.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(item => item.SessionGeneration).HasColumnName("session_generation").IsRequired();
        builder.Property(item => item.SessionRequestId).HasColumnName("session_request_id");
        builder.Property(item => item.RequestedWorkspace).HasColumnName("requested_workspace");
        builder.Property(item => item.HistoryAfterEventSeq).HasColumnName("history_after_event_seq").IsRequired();
        builder.Property(item => item.WorkspaceReceiptJson).HasColumnName("workspace_receipt_json");
        builder.Property(item => item.SessionMode).HasColumnName("session_mode").HasMaxLength(16);
        builder.Property(item => item.PermissionMode).HasColumnName("permission_mode").HasMaxLength(16);
        builder.Property(item => item.PermissionRevision).HasColumnName("permission_revision").HasDefaultValue(0L);
        builder.Property(item => item.OpenedAt).HasColumnName("opened_at").IsRequired();
        builder.Property(item => item.SessionClosedAt).HasColumnName("session_closed_at");
        builder.Property(item => item.SessionCloseReason).HasColumnName("session_close_reason").HasMaxLength(32);
        builder.Property(item => item.SessionActivityAt).HasColumnName("session_activity_at");
        builder.Property(item => item.ReportJson).HasColumnName("report_json");
        builder.Property(item => item.ReportInstanceId).HasColumnName("report_instance_id");
        builder.Property(item => item.ReportedAt).HasColumnName("reported_at");
        builder.Property(item => item.RuntimeJson).HasColumnName("runtime_json");
        builder.Property(item => item.BrowserSitesJson).HasColumnName("browser_sites_json");
        builder.Property(item => item.BrowserSitesRevision).HasColumnName("browser_sites_revision").HasDefaultValue(0L);
        builder.Ignore(item => item.SessionBranchId);
        builder.Ignore(item => item.IsOpen);
        // branch-sessions.md §3: one session per route and branch.
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.BranchId }).IsUnique();
        builder.HasIndex(item => new { item.ProjectId, item.BranchId });
        builder.HasIndex(item => item.ConnectorId);
        builder.HasIndex(item => item.AgentId);
        // Removing the member removes its branch sessions, like every other route table.
        builder.HasOne<ProjectMember>().WithMany().HasForeignKey(item => new { item.ProjectId, item.AgentId }).OnDelete(DeleteBehavior.Cascade);
    }
}

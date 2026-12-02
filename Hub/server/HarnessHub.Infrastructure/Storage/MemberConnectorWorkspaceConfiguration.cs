using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class MemberConnectorWorkspaceConfiguration : IEntityTypeConfiguration<MemberConnectorWorkspace>
{
    public void Configure(EntityTypeBuilder<MemberConnectorWorkspace> builder)
    {
        builder.ToTable("member_connector_workspaces");
        builder.HasKey(item => new { item.ProjectId, item.MembershipId, item.ConnectorId, item.BranchKey });
        builder.Property(item => item.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(item => item.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(item => item.BranchKey).HasColumnName("branch_key").IsRequired();
        builder.Property(item => item.WorkspacePath).HasColumnName("workspace_path").HasMaxLength(500).IsRequired();
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId });
        builder.HasIndex(item => item.ConnectorId);
        builder.HasOne<Project>().WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}

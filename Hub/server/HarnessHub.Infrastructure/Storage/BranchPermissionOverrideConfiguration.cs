using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class BranchPermissionOverrideConfiguration : IEntityTypeConfiguration<BranchPermissionOverride>
{
    public void Configure(EntityTypeBuilder<BranchPermissionOverride> builder)
    {
        builder.ToTable("branch_permission_overrides", table => table.HasCheckConstraint("ck_branch_permission_overrides_mode", "permission_mode IN ('workspace_write','full_access')"));
        builder.HasKey(item => new { item.BranchId, item.MembershipId });
        builder.Property(item => item.ProjectId).HasColumnName("project_id");
        builder.Property(item => item.BranchId).HasColumnName("branch_id");
        builder.Property(item => item.MembershipId).HasColumnName("membership_id");
        builder.Property(item => item.PermissionMode).HasColumnName("permission_mode").HasMaxLength(24).IsRequired();
        builder.HasOne<Project>().WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ConversationBranch>().WithMany().HasForeignKey(item => item.BranchId).OnDelete(DeleteBehavior.Restrict);
    }
}

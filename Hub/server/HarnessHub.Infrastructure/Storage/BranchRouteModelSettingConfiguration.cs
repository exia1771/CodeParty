using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class BranchRouteModelSettingConfiguration : IEntityTypeConfiguration<BranchRouteModelSetting>
{
    public void Configure(EntityTypeBuilder<BranchRouteModelSetting> builder)
    {
        builder.ToTable("branch_route_model_settings", table =>
            table.HasCheckConstraint("ck_branch_route_model_settings_revision", "revision >= 0"));
        builder.HasKey(item => new { item.ProjectId, item.MembershipId, item.BranchId });
        builder.Property(item => item.ProjectId).HasColumnName("project_id");
        builder.Property(item => item.MembershipId).HasColumnName("membership_id");
        builder.Property(item => item.BranchId).HasColumnName("branch_id");
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(item => item.Revision).HasColumnName("revision").IsRequired();
        builder.Property(item => item.OverrideJson).HasColumnName("override_json");
        builder.Property(item => item.ReceiptJson).HasColumnName("receipt_json");
        builder.HasIndex(item => item.ConnectorId);
        builder.HasOne<ConversationBranch>().WithMany().HasForeignKey(item => item.BranchId).OnDelete(DeleteBehavior.Cascade);
    }
}

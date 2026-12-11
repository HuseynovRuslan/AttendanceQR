using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

/// <summary>
/// The scans kept for a person (KeptScan). Tenant-scoped like every attendance row (FK, index and query filter in
/// AppDbContext). No foreign key to the record it was judged against, nor to the branch: that record may be voided or
/// deleted by a person later, and the kept scan — evidence of a tap — must outlive it. The person's own key is Restrict,
/// like their records': deleting somebody with kept scans is a delete of their attendance history (DeleteRules).
/// </summary>
public class KeptScanConfiguration : IEntityTypeConfiguration<KeptScan>
{
    public void Configure(EntityTypeBuilder<KeptScan> builder)
    {
        builder.ToTable("KeptScans");
        builder.HasKey(k => k.Id);
        builder.Property(k => k.Reason).HasMaxLength(32).IsRequired();
        builder.Property(k => k.Resolution).HasMaxLength(32);
        builder.Property(k => k.ResolutionNote).HasMaxLength(500);

        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(k => k.EmployeeId)
            .OnDelete(DeleteBehavior.Restrict);

        // «Problemlər» reads the waiting ones — a handful at any time, however long the history grows: the same
        // partial-index shape as the records' review list (IX_AttendanceRecords_ReviewOpen).
        builder.HasIndex(k => new { k.TenantId, k.AttendanceDate }, "IX_KeptScans_Waiting")
            .HasFilter("\"ResolvedAtUtc\" IS NULL");
        // A stretch's own waiting scans — read beside the stretch (DeferCheckOutAsync, the decision screens).
        builder.HasIndex(k => k.RelatedRecordId, "IX_KeptScans_RelatedRecord")
            .HasFilter("\"RelatedRecordId\" IS NOT NULL AND \"ResolvedAtUtc\" IS NULL");
        // One kept row per tap: the ledger (ProcessedScans) answers a replay first; this is the belt to it.
        builder.HasIndex(k => new { k.TenantId, k.ClientScanId }, "IX_KeptScans_ClientScanId")
            .IsUnique()
            .HasFilter("\"ClientScanId\" IS NOT NULL");
        builder.HasIndex(k => new { k.TenantId, k.EmployeeId, k.ScanAtUtc });
    }
}

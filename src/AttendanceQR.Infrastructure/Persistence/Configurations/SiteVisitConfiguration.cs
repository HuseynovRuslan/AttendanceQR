using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

public class SiteVisitConfiguration : IEntityTypeConfiguration<SiteVisit>
{
    public void Configure(EntityTypeBuilder<SiteVisit> builder)
    {
        builder.ToTable("SiteVisits");

        builder.HasKey(v => v.Id);

        builder.Property(v => v.FaceStatus).HasConversion<int>();
        builder.Property(v => v.Review).HasConversion<int>();
        builder.Property(v => v.Note).HasMaxLength(500);
        builder.Property(v => v.ReviewNote).HasMaxLength(500);
        builder.Property(v => v.PhotoKey).HasMaxLength(300);

        // The management list and its map: a company's visits over a date range, newest first.
        builder.HasIndex(v => new { v.TenantId, v.VisitedAtUtc });

        // One person's visits (their own list, the employee filter).
        builder.HasIndex(v => new { v.TenantId, v.EmployeeId, v.VisitedAtUtc });

        // The worker's queue: pending checks that are due.
        builder.HasIndex(v => new { v.TenantId, v.FaceStatus, v.Review });

        // «Needs a decision» — the menu badge's count, asked for while a panel is open, and the list's «review» filter.
        // Only the visits waiting for a manager are in it, so both read the few hundred that wait instead of every visit
        // the company ever made: «not verified, not pending» cannot use the index above, and without this one the badge
        // read the whole table (45 ms at 100 000 visits, measured on PostgreSQL 18, and growing with every month kept).
        // The filter is SiteVisitRules.NeedsReview exactly as the server writes it in SQL — a test holds the two together,
        // since a predicate the filter does not match is quietly answered without the index. A visit that reached the
        // server late (SyncedLate) waits for a manager even with a matching face, so it is in here too — as the flag
        // decided on arrival, not a time difference: «the phone sent no time at all» counts as late, and the stored
        // columns cannot say that afterwards (ClientReportedAtUtc falls back to the server's clock).
        builder.HasIndex(v => new { v.TenantId, v.VisitedAtUtc }, "IX_SiteVisits_NeedsReview")
            .HasFilter($"\"Review\" = {(int)SiteVisitReview.None} AND \"FaceStatus\" <> {(int)SiteVisitFaceStatus.Pending} AND (\"FaceStatus\" <> {(int)SiteVisitFaceStatus.Verified} OR \"SyncedLate\")");

        // A visit sent twice — a retry over a bad connection, the offline queue after a lost answer — is one visit.
        // The controller looks it up first; this is the guarantee when two sends race.
        builder.HasIndex(v => new { v.TenantId, v.EmployeeId, v.ClientVisitId }).IsUnique();

        // A visit means nothing without its person, and must not stand in the way of deleting them (the employee
        // delete removes dependent rows with ExecuteDelete, which only the database's cascade can follow).
        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(v => v.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

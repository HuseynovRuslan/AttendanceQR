using AttendanceQR.Domain.Entities;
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

        // The worker's queue (pending checks that are due) and the review count.
        builder.HasIndex(v => new { v.TenantId, v.FaceStatus, v.Review });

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

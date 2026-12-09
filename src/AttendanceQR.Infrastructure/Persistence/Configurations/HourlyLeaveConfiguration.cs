using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

public class HourlyLeaveConfiguration : IEntityTypeConfiguration<HourlyLeave>
{
    public void Configure(EntityTypeBuilder<HourlyLeave> builder)
    {
        builder.ToTable("HourlyLeaves");

        builder.HasKey(h => h.Id);

        builder.Property(h => h.Status).HasConversion<int>();
        builder.Property(h => h.Reason).HasMaxLength(500).IsRequired();
        builder.Property(h => h.DecisionNote).HasMaxLength(500);

        // One person's leaves around a day: the day arithmetic («approved, on this date»), the overlap check and the
        // person's own list all start here.
        builder.HasIndex(h => new { h.TenantId, h.EmployeeId, h.Date });

        // The approver's queue and the reports: a company's leaves by state and day.
        builder.HasIndex(h => new { h.TenantId, h.Status, h.Date });

        // A submit retried over a bad connection is one request. The controller looks it up first; this is the
        // guarantee when two retries race (the in-memory test provider does not enforce it).
        builder.HasIndex(h => new { h.TenantId, h.EmployeeId, h.ClientRequestId })
            .IsUnique()
            .HasFilter("\"ClientRequestId\" IS NOT NULL");

        // A leave means nothing without its person, and must not stand in the way of deleting them (the employee
        // delete removes dependent rows with ExecuteDelete, which only the database's cascade can follow).
        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(h => h.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

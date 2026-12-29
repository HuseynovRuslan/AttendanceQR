using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

/// <summary>
/// The HR card (HR Faza 1A). Its company key, the foreign key to Tenants and the query filter are set centrally in
/// AppDbContext, like every tenant-scoped table.
/// </summary>
public class EmployeeHrProfileConfiguration : IEntityTypeConfiguration<EmployeeHrProfile>
{
    public void Configure(EntityTypeBuilder<EmployeeHrProfile> builder)
    {
        builder.ToTable("EmployeeHrProfiles", t =>
            // Prior service is all there or all absent: three numbers, the document they came from and when they were
            // confirmed — never a year without its months, nor a number nobody can say where it came from. «Known, and
            // zero» is a full row of zeros; «not known» is a row of nulls. The confirmer alone may be empty in a known
            // row: deleting their account clears the reference and leaves the fact.
            //
            // The IS NOT NULLs of the second half are not redundant: a CHECK passes when its expression is NULL, and
            // «NULL BETWEEN 0 AND 11» is NULL — without them a year with no months would pass (found on PostgreSQL by
            // HrProfilePgTests, 29.12.2026). With them neither half can be NULL, only true or false.
            t.HasCheckConstraint("CK_EmployeeHrProfiles_PriorService",
                "(\"PriorServiceYears\" IS NULL AND \"PriorServiceMonths\" IS NULL AND \"PriorServiceDays\" IS NULL"
                + " AND \"PriorServiceSource\" IS NULL AND \"PriorServiceConfirmedAtUtc\" IS NULL AND \"PriorServiceConfirmedById\" IS NULL)"
                + " OR (\"PriorServiceYears\" IS NOT NULL AND \"PriorServiceMonths\" IS NOT NULL AND \"PriorServiceDays\" IS NOT NULL"
                + " AND \"PriorServiceSource\" IS NOT NULL AND \"PriorServiceConfirmedAtUtc\" IS NOT NULL"
                + " AND \"PriorServiceYears\" BETWEEN 0 AND 60 AND \"PriorServiceMonths\" BETWEEN 0 AND 11"
                + " AND \"PriorServiceDays\" BETWEEN 0 AND 30 AND \"PriorServiceSource\" IN (1, 2, 3))"));

        // One card per person, and the person is the key. Deleting the person deletes their card; the audit rows of
        // its changes stay (AuditLogs.EmployeeId is set null, the target stays in the row's JSON).
        builder.HasKey(p => p.EmployeeId);
        builder.HasOne<Employee>().WithOne()
            .HasForeignKey<EmployeeHrProfile>(p => p.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(p => p.PriorServiceSource).HasConversion<int>();

        // Who confirmed and who last saved are references, not names: a deleted account empties them and leaves the card.
        builder.HasOne<Employee>().WithMany()
            .HasForeignKey(p => p.PriorServiceConfirmedById)
            .OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<Employee>().WithMany()
            .HasForeignKey(p => p.UpdatedById)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Property(p => p.Version).IsConcurrencyToken();
    }
}

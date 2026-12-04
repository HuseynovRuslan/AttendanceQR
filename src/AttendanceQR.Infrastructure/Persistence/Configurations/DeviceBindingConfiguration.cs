using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

public class DeviceBindingConfiguration : IEntityTypeConfiguration<DeviceBinding>
{
    public void Configure(EntityTypeBuilder<DeviceBinding> builder)
    {
        builder.ToTable("DeviceBindings");

        builder.HasKey(d => d.Id);

        builder.Property(d => d.DeviceFingerprint)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(d => d.DeviceLabel)
            .HasMaxLength(100);

        builder.Property(d => d.LastSeenAtUtc)
            .IsRequired();

        builder.Property(d => d.BoundVia)
            .HasConversion<int>();

        // 1-to-many: an employee holds one binding per browser storage context.
        builder.HasOne<Employee>()
            .WithMany(e => e.DeviceBindings)
            .HasForeignKey(d => d.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);

        // One row per (employee, context) — including evicted ones, which are kept with
        // IsActive=false and reactivated if that context ever comes back.
        builder.HasIndex(d => new { d.EmployeeId, d.DeviceFingerprint })
            .IsUnique();

        // The other way round: «who else is on THIS phone?» — asked when a scan comes from a phone the person is not
        // bound to yet (the shared-device rule, and the refusal's owner list). Led by the employee, the index above
        // cannot answer it, so the company's bindings were read one by one (audit 03.12.2026, P2-9). TenantId first,
        // like every index the global query filter has to use.
        builder.HasIndex(d => new { d.TenantId, d.DeviceFingerprint }, "IX_DeviceBindings_TenantId_DeviceFingerprint");
    }
}

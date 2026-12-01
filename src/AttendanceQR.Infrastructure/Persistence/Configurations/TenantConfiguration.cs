using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

public class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> b)
    {
        b.ToTable("Tenants");
        b.HasKey(t => t.Id);

        b.Property(t => t.Name).IsRequired().HasMaxLength(200);
        b.Property(t => t.Slug).IsRequired().HasMaxLength(60);
        b.HasIndex(t => t.Slug).IsUnique();
        b.Property(t => t.DisplayName).IsRequired().HasMaxLength(200);
        b.Property(t => t.LogoKey).HasMaxLength(512);
        b.Property(t => t.Color).HasMaxLength(20);

        // The company profile the operator console keeps. All optional, so the migration adds nullable
        // columns and every existing company simply has none of it yet.
        b.Property(t => t.TaxId).HasMaxLength(10);
        b.Property(t => t.Industry).HasMaxLength(100);
        b.Property(t => t.ContactName).HasMaxLength(200);
        b.Property(t => t.ContactEmail).HasMaxLength(256);
        b.Property(t => t.ContactPhone).HasMaxLength(32);
    }
}

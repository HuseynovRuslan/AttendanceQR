using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AttendanceQR.Infrastructure.Persistence.Configurations;

/// <summary>
/// The break-glass codes of B1.1 (OperatorUnlockCode). GLOBAL like OperatorProfiles: no TenantId, no query filter, and no
/// foreign key to Employees — an operator is a platform concept, and a code row must never stand in the way of deleting
/// the person or their company (the rows go after 30 days on their own).
/// </summary>
public class OperatorUnlockCodeConfiguration : IEntityTypeConfiguration<OperatorUnlockCode>
{
    public void Configure(EntityTypeBuilder<OperatorUnlockCode> builder)
    {
        builder.ToTable("OperatorUnlockCodes");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.CodeHash).IsRequired();
        builder.Property(c => c.IssuedBy).HasMaxLength(200);
        builder.Property(c => c.Reason).HasMaxLength(300);
        // Every read is «this account's codes»: the sign-in's lookup and the issue limits.
        builder.HasIndex(c => c.EmployeeId);
    }
}

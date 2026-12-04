using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScanLookupIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_DeviceBindings_TenantId_DeviceFingerprint",
                table: "DeviceBindings",
                columns: new[] { "TenantId", "DeviceFingerprint" });

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_LastCheckOut",
                table: "AttendanceRecords",
                columns: new[] { "TenantId", "EmployeeId", "CheckOutAtUtc" },
                filter: "\"CheckOutAtUtc\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DeviceBindings_TenantId_DeviceFingerprint",
                table: "DeviceBindings");

            migrationBuilder.DropIndex(
                name: "IX_AttendanceRecords_LastCheckOut",
                table: "AttendanceRecords");
        }
    }
}

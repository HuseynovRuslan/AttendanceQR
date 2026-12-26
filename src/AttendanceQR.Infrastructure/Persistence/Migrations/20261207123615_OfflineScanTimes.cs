using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OfflineScanTimes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Deploy safety (docs/sec003-oflayn-migration.md). The ALTERs take ACCESS EXCLUSIVE on AttendanceRecords and
            // hold it to COMMIT; while they WAIT for it (behind a long report, a pg_dump) every later query on the table
            // queues behind them. Measured on 18 MB / 50k rows: the whole migration holds its locks ~0.1 s. The wait is
            // bounded by the start-up runner, for every migration (StartupMigrations: 5 s, then the whole migration fails
            // and is retried) — not by a SQL line here, which the release helper rightly reads as a non-additive operation.
            migrationBuilder.AddColumn<int>(
                name: "CheckInOfflineFlags",
                table: "AttendanceRecords",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "CheckInReceivedAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CheckOutOfflineFlags",
                table: "AttendanceRecords",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "CheckOutReceivedAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OfflineReviewedAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OfflineReviewedByEmployeeId",
                table: "AttendanceRecords",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProcessedScans_Employee_ProcessedAt",
                table: "ProcessedScans",
                columns: new[] { "TenantId", "EmployeeId", "ProcessedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_OfflineToReview",
                table: "AttendanceRecords",
                columns: new[] { "TenantId", "AttendanceDate" },
                filter: "(\"CheckInOfflineFlags\" <> 0 OR \"CheckOutOfflineFlags\" <> 0) AND \"OfflineReviewedAtUtc\" IS NULL AND \"VoidedAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Kept here: a rollback is run by hand from `dotnet ef migrations script` (docs/sec003-oflayn-migration.md),
            // outside the start-up runner that bounds the wait on the way up — so the script bounds its own. The release
            // helper reads Up() only; Down() legitimately does what a rollback has to.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");

            migrationBuilder.DropIndex(
                name: "IX_ProcessedScans_Employee_ProcessedAt",
                table: "ProcessedScans");

            migrationBuilder.DropIndex(
                name: "IX_AttendanceRecords_OfflineToReview",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckInOfflineFlags",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckInReceivedAtUtc",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutOfflineFlags",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutReceivedAtUtc",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "OfflineReviewedAtUtc",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "OfflineReviewedByEmployeeId",
                table: "AttendanceRecords");
        }
    }
}

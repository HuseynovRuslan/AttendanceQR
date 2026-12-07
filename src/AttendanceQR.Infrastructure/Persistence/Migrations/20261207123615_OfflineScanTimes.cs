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

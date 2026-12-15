using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AttendanceReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ProposedCheckOutAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ProposedCheckOutScanId",
                table: "AttendanceRecords",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReviewRaisedAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewReason",
                table: "AttendanceRecords",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReviewResolvedAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReviewResolvedByEmployeeId",
                table: "AttendanceRecords",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_ReviewOpen",
                table: "AttendanceRecords",
                columns: new[] { "TenantId", "AttendanceDate" },
                filter: "\"ReviewReason\" IS NOT NULL AND \"ReviewResolvedAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AttendanceRecords_ReviewOpen",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "ProposedCheckOutAtUtc",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "ProposedCheckOutScanId",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "ReviewRaisedAtUtc",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "ReviewReason",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "ReviewResolvedAtUtc",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "ReviewResolvedByEmployeeId",
                table: "AttendanceRecords");
        }
    }
}

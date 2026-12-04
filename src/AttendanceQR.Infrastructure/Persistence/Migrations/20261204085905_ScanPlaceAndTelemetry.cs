using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScanPlaceAndTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CheckInAccuracyMeters",
                table: "AttendanceRecords",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CheckInMockLocation",
                table: "AttendanceRecords",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CheckOutAccuracyMeters",
                table: "AttendanceRecords",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CheckOutMockLocation",
                table: "AttendanceRecords",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ScanTelemetry",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Build = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Platform = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Model = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OsVersion = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    MemoryGb = table.Column<double>(type: "double precision", nullable: true),
                    Network = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    TotalMs = table.Column<int>(type: "integer", nullable: true),
                    ServerMs = table.Column<int>(type: "integer", nullable: true),
                    Steps = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Flags = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    NoPhotoReason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Message = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    Stack = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Path = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScanTelemetry", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ScanTelemetry_ReceivedAtUtc",
                table: "ScanTelemetry",
                column: "ReceivedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ScanTelemetry_TenantId_ReceivedAtUtc",
                table: "ScanTelemetry",
                columns: new[] { "TenantId", "ReceivedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ScanTelemetry");

            migrationBuilder.DropColumn(
                name: "CheckInAccuracyMeters",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckInMockLocation",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutAccuracyMeters",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutMockLocation",
                table: "AttendanceRecords");
        }
    }
}

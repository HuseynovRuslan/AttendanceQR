using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KeptScans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KeptScans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmployeeId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttendanceDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ScanAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Offline = table.Column<bool>(type: "boolean", nullable: false),
                    OfflineFlags = table.Column<int>(type: "integer", nullable: false),
                    ClientScanId = table.Column<Guid>(type: "uuid", nullable: true),
                    Qrless = table.Column<bool>(type: "boolean", nullable: false),
                    Latitude = table.Column<double>(type: "double precision", nullable: false),
                    Longitude = table.Column<double>(type: "double precision", nullable: false),
                    AccuracyMeters = table.Column<int>(type: "integer", nullable: true),
                    MockLocation = table.Column<bool>(type: "boolean", nullable: true),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RelatedRecordId = table.Column<Guid>(type: "uuid", nullable: true),
                    Photo = table.Column<byte[]>(type: "bytea", nullable: true),
                    ResolvedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedByEmployeeId = table.Column<Guid>(type: "uuid", nullable: true),
                    Resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ResultRecordId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolutionNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KeptScans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KeptScans_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KeptScans_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KeptScans_ClientScanId",
                table: "KeptScans",
                columns: new[] { "TenantId", "ClientScanId" },
                unique: true,
                filter: "\"ClientScanId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_KeptScans_EmployeeId",
                table: "KeptScans",
                column: "EmployeeId");

            migrationBuilder.CreateIndex(
                name: "IX_KeptScans_RelatedRecord",
                table: "KeptScans",
                column: "RelatedRecordId",
                filter: "\"RelatedRecordId\" IS NOT NULL AND \"ResolvedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_KeptScans_TenantId",
                table: "KeptScans",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_KeptScans_TenantId_EmployeeId_ScanAtUtc",
                table: "KeptScans",
                columns: new[] { "TenantId", "EmployeeId", "ScanAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_KeptScans_Waiting",
                table: "KeptScans",
                columns: new[] { "TenantId", "AttendanceDate" },
                filter: "\"ResolvedAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KeptScans");
        }
    }
}

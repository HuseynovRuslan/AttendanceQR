using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSiteVisits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SiteVisits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmployeeId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    StructureId = table.Column<Guid>(type: "uuid", nullable: true),
                    VisitedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClientReportedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WasOffline = table.Column<bool>(type: "boolean", nullable: false),
                    ClockAdjusted = table.Column<bool>(type: "boolean", nullable: false),
                    Latitude = table.Column<double>(type: "double precision", nullable: false),
                    Longitude = table.Column<double>(type: "double precision", nullable: false),
                    AccuracyMeters = table.Column<double>(type: "double precision", nullable: true),
                    LowAccuracy = table.Column<bool>(type: "boolean", nullable: false),
                    MockLocation = table.Column<bool>(type: "boolean", nullable: true),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PhotoKey = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    FaceStatus = table.Column<int>(type: "integer", nullable: false),
                    FaceScore = table.Column<int>(type: "integer", nullable: true),
                    FaceCheckedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FaceCheckAttempts = table.Column<int>(type: "integer", nullable: false),
                    NextFaceCheckAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Review = table.Column<int>(type: "integer", nullable: false),
                    ReviewedByEmployeeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReviewNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ClientVisitId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SiteVisits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SiteVisits_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SiteVisits_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_EmployeeId",
                table: "SiteVisits",
                column: "EmployeeId");

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_TenantId",
                table: "SiteVisits",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_TenantId_EmployeeId_ClientVisitId",
                table: "SiteVisits",
                columns: new[] { "TenantId", "EmployeeId", "ClientVisitId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_TenantId_EmployeeId_VisitedAtUtc",
                table: "SiteVisits",
                columns: new[] { "TenantId", "EmployeeId", "VisitedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_TenantId_FaceStatus_Review",
                table: "SiteVisits",
                columns: new[] { "TenantId", "FaceStatus", "Review" });

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_TenantId_VisitedAtUtc",
                table: "SiteVisits",
                columns: new[] { "TenantId", "VisitedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SiteVisits");
        }
    }
}

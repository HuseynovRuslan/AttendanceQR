using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SiteVisitsSyncedLate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SiteVisits_NeedsReview",
                table: "SiteVisits");

            migrationBuilder.AddColumn<bool>(
                name: "SyncedLate",
                table: "SiteVisits",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_NeedsReview",
                table: "SiteVisits",
                columns: new[] { "TenantId", "VisitedAtUtc" },
                filter: "\"Review\" = 0 AND \"FaceStatus\" <> 0 AND (\"FaceStatus\" <> 1 OR \"SyncedLate\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SiteVisits_NeedsReview",
                table: "SiteVisits");

            migrationBuilder.DropColumn(
                name: "SyncedLate",
                table: "SiteVisits");

            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_NeedsReview",
                table: "SiteVisits",
                columns: new[] { "TenantId", "VisitedAtUtc" },
                filter: "\"Review\" = 0 AND \"FaceStatus\" <> 1 AND \"FaceStatus\" <> 0");
        }
    }
}

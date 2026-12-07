using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SiteVisitsNeedsReviewIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SiteVisits_NeedsReview",
                table: "SiteVisits",
                columns: new[] { "TenantId", "VisitedAtUtc" },
                filter: "\"Review\" = 0 AND \"FaceStatus\" <> 1 AND \"FaceStatus\" <> 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SiteVisits_NeedsReview",
                table: "SiteVisits");
        }
    }
}

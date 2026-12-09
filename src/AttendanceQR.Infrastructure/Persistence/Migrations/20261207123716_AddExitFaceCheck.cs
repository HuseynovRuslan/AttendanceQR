using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddExitFaceCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CheckOutFaceMatchScore",
                table: "AttendanceRecords",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CheckOutFaceMatchStatus",
                table: "AttendanceRecords",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckOutPhotoKey",
                table: "AttendanceRecords",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckOutPhotoMissing",
                table: "AttendanceRecords",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CheckOutPhotoTakenAtUtc",
                table: "AttendanceRecords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PendingCheckOutPhotos",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecordId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmployeeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Bytes = table.Column<byte[]>(type: "bytea", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UploadedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingCheckOutPhotos", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PendingCheckOutPhotos_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PendingCheckOutPhotos_RecordId",
                table: "PendingCheckOutPhotos",
                column: "RecordId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PendingCheckOutPhotos_TenantId",
                table: "PendingCheckOutPhotos",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_PendingCheckOutPhotos_TenantId_NextAttemptUtc",
                table: "PendingCheckOutPhotos",
                columns: new[] { "TenantId", "NextAttemptUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PendingCheckOutPhotos");

            migrationBuilder.DropColumn(
                name: "CheckOutFaceMatchScore",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutFaceMatchStatus",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutPhotoKey",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutPhotoMissing",
                table: "AttendanceRecords");

            migrationBuilder.DropColumn(
                name: "CheckOutPhotoTakenAtUtc",
                table: "AttendanceRecords");
        }
    }
}

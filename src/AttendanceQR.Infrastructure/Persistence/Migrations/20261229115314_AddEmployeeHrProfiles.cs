using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AttendanceQR.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEmployeeHrProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EmployeeHrProfiles",
                columns: table => new
                {
                    EmployeeId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PriorServiceYears = table.Column<short>(type: "smallint", nullable: true),
                    PriorServiceMonths = table.Column<short>(type: "smallint", nullable: true),
                    PriorServiceDays = table.Column<short>(type: "smallint", nullable: true),
                    PriorServiceSource = table.Column<int>(type: "integer", nullable: true),
                    PriorServiceConfirmedById = table.Column<Guid>(type: "uuid", nullable: true),
                    PriorServiceConfirmedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedById = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmployeeHrProfiles", x => x.EmployeeId);
                    table.CheckConstraint("CK_EmployeeHrProfiles_PriorService", "(\"PriorServiceYears\" IS NULL AND \"PriorServiceMonths\" IS NULL AND \"PriorServiceDays\" IS NULL AND \"PriorServiceSource\" IS NULL AND \"PriorServiceConfirmedAtUtc\" IS NULL AND \"PriorServiceConfirmedById\" IS NULL) OR (\"PriorServiceYears\" IS NOT NULL AND \"PriorServiceMonths\" IS NOT NULL AND \"PriorServiceDays\" IS NOT NULL AND \"PriorServiceSource\" IS NOT NULL AND \"PriorServiceConfirmedAtUtc\" IS NOT NULL AND \"PriorServiceYears\" BETWEEN 0 AND 60 AND \"PriorServiceMonths\" BETWEEN 0 AND 11 AND \"PriorServiceDays\" BETWEEN 0 AND 30 AND \"PriorServiceSource\" IN (1, 2, 3))");
                    table.ForeignKey(
                        name: "FK_EmployeeHrProfiles_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_EmployeeHrProfiles_Employees_PriorServiceConfirmedById",
                        column: x => x.PriorServiceConfirmedById,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_EmployeeHrProfiles_Employees_UpdatedById",
                        column: x => x.UpdatedById,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_EmployeeHrProfiles_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EmployeeHrProfiles_PriorServiceConfirmedById",
                table: "EmployeeHrProfiles",
                column: "PriorServiceConfirmedById");

            migrationBuilder.CreateIndex(
                name: "IX_EmployeeHrProfiles_TenantId",
                table: "EmployeeHrProfiles",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_EmployeeHrProfiles_UpdatedById",
                table: "EmployeeHrProfiles",
                column: "UpdatedById");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EmployeeHrProfiles");
        }
    }
}

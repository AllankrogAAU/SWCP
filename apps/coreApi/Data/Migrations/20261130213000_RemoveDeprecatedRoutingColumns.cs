using coreApi.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace coreApi.Data.Migrations;

[DbContext(typeof(CoreDbContext))]
[Migration("20261130213000_RemoveDeprecatedRoutingColumns")]
public partial class RemoveDeprecatedRoutingColumns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ConfidenceScorePercent",
            table: "Submissions");

        migrationBuilder.DropColumn(
            name: "DiagnosisConfidence",
            table: "Submissions");

        migrationBuilder.DropColumn(
            name: "RootCauseCategory",
            table: "Submissions");

        migrationBuilder.DropIndex(
            name: "IX_Submissions_Status_UpdatedAtUtc",
            table: "Submissions");

        migrationBuilder.CreateIndex(
            name: "IX_Submissions_Status_UpdatedAtUtc",
            table: "Submissions",
            columns: new[] { "Status", "UpdatedAtUtc" },
            filter: "\"Status\" IN ('PENDING', 'SANDBOX_QUEUED', 'SANDBOX_PROCESSING', 'ROUTING_QUEUED', 'LLM_QUEUED', 'LLM_PROCESSING')");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Submissions_Status_UpdatedAtUtc",
            table: "Submissions");

        migrationBuilder.AddColumn<double>(
            name: "ConfidenceScorePercent",
            table: "Submissions",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DiagnosisConfidence",
            table: "Submissions",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RootCauseCategory",
            table: "Submissions",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Submissions_Status_UpdatedAtUtc",
            table: "Submissions",
            columns: new[] { "Status", "UpdatedAtUtc" },
            filter: "\"Status\" IN ('PENDING', 'SANDBOX_QUEUED', 'SANDBOX_PROCESSING', 'LLM_QUEUED', 'LLM_PROCESSING')");
    }
}

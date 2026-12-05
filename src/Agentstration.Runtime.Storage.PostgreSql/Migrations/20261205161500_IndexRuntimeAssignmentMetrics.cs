using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Agentstration.Runtime.Storage.PostgreSql.Migrations;

[DbContext(typeof(RuntimeRunDbContext))]
[Migration("20261205161500_IndexRuntimeAssignmentMetrics")]
public sealed class IndexRuntimeAssignmentMetrics : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateIndex(
            name: "IX_RuntimeWorkerAssignments_ScopeRef_UpdatedAt_AssignmentId",
            schema: "runtime",
            table: "RuntimeWorkerAssignments",
            columns: ["ScopeRef", "UpdatedAt", "AssignmentId"]);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropIndex(
            name: "IX_RuntimeWorkerAssignments_ScopeRef_UpdatedAt_AssignmentId",
            schema: "runtime",
            table: "RuntimeWorkerAssignments");
}

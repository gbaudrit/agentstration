using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Agentstration.ResourcePlanning.Storage.PostgreSql.Migrations;

[DbContext(typeof(ResourcePlanningDbContext))]
[Migration("20261227113000_AddReconciliationExecutionOperations")]
public sealed class AddReconciliationExecutionOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ReconciliationExecutionOperations",
            schema: "resource_planning",
            columns: table => new
            {
                ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                PlanJson = table.Column<string>(type: "text", nullable: false),
                StateJson = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_ReconciliationExecutionOperations",
                value => new { value.ActorId, value.Scope, value.OperationId }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "ReconciliationExecutionOperations", schema: "resource_planning");
}

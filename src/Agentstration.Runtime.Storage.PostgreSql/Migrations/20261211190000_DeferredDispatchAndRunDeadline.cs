using Microsoft.EntityFrameworkCore.Migrations;

namespace Agentstration.Runtime.Storage.PostgreSql.Migrations;

public partial class DeferredDispatchAndRunDeadline : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>("DeferredDispatchAt", "RuntimeWorkerAssignments", schema: "runtime", type: "bigint", nullable: true);
        migrationBuilder.AddColumn<long>("RunDeadline", "RuntimeWorkerAssignments", schema: "runtime", type: "bigint", nullable: true);
        migrationBuilder.AddColumn<Guid>("OwnerAssignmentId", "RuntimeWorkerAssignments", schema: "runtime", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<string>("OwnerScopeRef", "RuntimeWorkerAssignments", schema: "runtime", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.CreateIndex("IX_RuntimeWorkerAssignments_Owner", "RuntimeWorkerAssignments",
            new[] { "OwnerScopeRef", "OwnerAssignmentId", "State" }, schema: "runtime");
        migrationBuilder.CreateIndex("IX_RuntimeWorkerAssignments_DeferredDispatch", "RuntimeWorkerAssignments",
            new[] { "State", "DeferredDispatchAt", "CreatedAt", "AssignmentId" }, schema: "runtime");
        migrationBuilder.CreateIndex("IX_RuntimeWorkerAssignments_State_RunDeadline", "RuntimeWorkerAssignments",
            new[] { "State", "RunDeadline" }, schema: "runtime");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("IX_RuntimeWorkerAssignments_State_RunDeadline", "RuntimeWorkerAssignments", schema: "runtime");
        migrationBuilder.DropIndex("IX_RuntimeWorkerAssignments_DeferredDispatch", "RuntimeWorkerAssignments", schema: "runtime");
        migrationBuilder.DropIndex("IX_RuntimeWorkerAssignments_Owner", "RuntimeWorkerAssignments", schema: "runtime");
        migrationBuilder.DropColumn("OwnerAssignmentId", "RuntimeWorkerAssignments", schema: "runtime");
        migrationBuilder.DropColumn("OwnerScopeRef", "RuntimeWorkerAssignments", schema: "runtime");
        migrationBuilder.DropColumn("RunDeadline", "RuntimeWorkerAssignments", schema: "runtime");
        migrationBuilder.DropColumn("DeferredDispatchAt", "RuntimeWorkerAssignments", schema: "runtime");
    }
}

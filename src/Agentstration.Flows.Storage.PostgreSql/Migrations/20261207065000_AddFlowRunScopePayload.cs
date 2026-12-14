using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Agentstration.Flows.Storage.PostgreSql.Migrations;

[DbContext(typeof(FlowDbContext))]
[Migration("20261207065000_AddFlowRunScopePayload")]
public sealed class AddFlowRunScopePayload : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(
            name: "RunScopePayload",
            schema: "flow",
            table: "FlowResources",
            type: "text",
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "RunScopePayload", schema: "flow", table: "FlowResources");
}

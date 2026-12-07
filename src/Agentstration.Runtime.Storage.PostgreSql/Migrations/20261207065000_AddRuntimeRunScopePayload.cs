using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Agentstration.Runtime.Storage.PostgreSql.Migrations;

[DbContext(typeof(RuntimeRunDbContext))]
[Migration("20261207065000_AddRuntimeRunScopePayload")]
public sealed class AddRuntimeRunScopePayload : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(
            name: "RunScopePayload",
            schema: "runtime",
            table: "RuntimeRuns",
            type: "text",
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "RunScopePayload", schema: "runtime", table: "RuntimeRuns");
}

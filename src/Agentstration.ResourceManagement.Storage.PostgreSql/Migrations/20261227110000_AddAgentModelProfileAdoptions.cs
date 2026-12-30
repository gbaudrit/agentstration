using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentstration.ResourceManagement.Storage.PostgreSql.Migrations;

[DbContext(typeof(ResourceManagementDbContext))]
[Migration("20261227110000_AddAgentModelProfileAdoptions")]
public sealed class AddAgentModelProfileAdoptions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "AgentModelProfileAdoptionReceipts",
        schema: "management",
        columns: table => new
        {
            OwnerScopeRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
            ActionId = table.Column<Guid>(type: "uuid", nullable: false),
            Payload = table.Column<string>(type: "text", nullable: false)
        },
        constraints: table => table.PrimaryKey("PK_AgentModelProfileAdoptionReceipts", value => new { value.OwnerScopeRef, value.ActionId }));

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "AgentModelProfileAdoptionReceipts", schema: "management");
}

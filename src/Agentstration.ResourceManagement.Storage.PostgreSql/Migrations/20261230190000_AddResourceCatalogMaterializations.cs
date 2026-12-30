using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentstration.ResourceManagement.Storage.PostgreSql.Migrations;

[DbContext(typeof(ResourceManagementDbContext))]
[Migration("20261230190000_AddResourceCatalogMaterializations")]
public sealed class AddResourceCatalogMaterializations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "ResourceCatalogMaterializationReceipts",
        schema: "management",
        columns: table => new
        {
            OwnerScopeRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
            Fingerprint = table.Column<string>(type: "character varying(71)", maxLength: 71, nullable: false),
            Payload = table.Column<string>(type: "text", nullable: false)
        },
        constraints: table => table.PrimaryKey("PK_ResourceCatalogMaterializationReceipts", value => new { value.OwnerScopeRef, value.Fingerprint }));

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "ResourceCatalogMaterializationReceipts", schema: "management");
}

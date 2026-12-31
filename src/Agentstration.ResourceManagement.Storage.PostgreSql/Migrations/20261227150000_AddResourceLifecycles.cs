using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentstration.ResourceManagement.Storage.PostgreSql.Migrations;

[DbContext(typeof(ResourceManagementDbContext))]
[Migration("20261227150000_AddResourceLifecycles")]
public sealed class AddResourceLifecycles : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ResourceLifecycles",
            schema: "management",
            columns: table => new
            {
                Uid = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Version = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ScopeRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Namespace = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                IsListed = table.Column<bool>(type: "boolean", nullable: false),
                IsDeprecated = table.Column<bool>(type: "boolean", nullable: false),
                ReplacementJson = table.Column<string>(type: "text", nullable: true),
                ETag = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_ResourceLifecycles", row => new { row.Uid, row.Kind, row.Version }));

        migrationBuilder.CreateIndex(name: "IX_ResourceLifecycles_ScopeRef", schema: "management",
            table: "ResourceLifecycles", column: "ScopeRef");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "ResourceLifecycles", schema: "management");
}

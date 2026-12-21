using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace BTCPayServer.Plugins.Maza.Data.Migrations;

[DbContext(typeof(MazaDbContext))]
[Migration("20261217000000_Init")]
public class Init : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "MazaPlugin");

        migrationBuilder.CreateTable(
            name: "Addresses",
            schema: "MazaPlugin",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                InvoiceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                ReservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Addresses", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Addresses_Address",
            schema: "MazaPlugin",
            table: "Addresses",
            column: "Address",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Addresses_InvoiceId",
            schema: "MazaPlugin",
            table: "Addresses",
            column: "InvoiceId",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "Addresses", schema: "MazaPlugin");
    }
}

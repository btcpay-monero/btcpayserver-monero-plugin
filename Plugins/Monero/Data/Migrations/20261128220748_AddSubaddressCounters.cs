using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.Monero.Data.Migrations;

/// <inheritdoc />
[DbContext(typeof(MoneroDbContext))]
[Migration("20261128220748_AddSubaddressCounters")]
public partial class AddSubaddressCounters : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MoneroSubaddressCounter",
            schema: "MoneroPlugin",
            columns: table => new
            {
                StoreId = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Major = table.Column<int>(type: "integer", nullable: false),
                LastMinor = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MoneroSubaddressCounter", x => new { x.StoreId, x.Major });
            });
    }
}
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.Monero.Data.Migrations;

/// <inheritdoc />
[DbContext(typeof(MoneroDbContext))]
[Migration("20261220203723_AddMoneroAccountLabels")]
public partial class AddMoneroAccountLabels : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AccountLabels",
            schema: "MoneroPlugin",
            columns: table => new
            {
                StoreId = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                AccountIndex = table.Column<long>(type: "bigint", nullable: false),
                Label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AccountLabels", x => new { x.StoreId, x.AccountIndex });
                table.ForeignKey(
                    name: "FK_AccountLabels_StoreWallets_StoreId",
                    column: x => x.StoreId,
                    principalSchema: "MoneroPlugin",
                    principalTable: "StoreWallets",
                    principalColumn: "StoreId",
                    onDelete: ReferentialAction.Cascade);
            });
    }
}
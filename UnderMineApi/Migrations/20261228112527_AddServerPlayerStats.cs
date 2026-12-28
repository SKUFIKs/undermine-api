using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddServerPlayerStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "server_player_stats",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    server_id = table.Column<long>(type: "bigint", nullable: false),
                    player_uuid = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    player_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    stat_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    stat_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    total = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<long>(type: "bigint", nullable: false),
                    received_at = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_player_stats", x => x.id);
                    table.ForeignKey(
                        name: "FK_server_player_stats_server_manifests_server_id",
                        column: x => x.server_id,
                        principalTable: "server_manifests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_server_player_stats_received_at",
                table: "server_player_stats",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "IX_server_player_stats_server_id_player_uuid_stat_type_stat_id",
                table: "server_player_stats",
                columns: new[] { "server_id", "player_uuid", "stat_type", "stat_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_server_player_stats_server_id_updated_at",
                table: "server_player_stats",
                columns: new[] { "server_id", "updated_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "server_player_stats");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddServerStatuses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "server_statuses",
                columns: table => new
                {
                    server_id = table.Column<long>(type: "bigint", nullable: false),
                    is_online = table.Column<bool>(type: "boolean", nullable: false),
                    players_online = table.Column<int>(type: "integer", nullable: true),
                    players_max = table.Column<int>(type: "integer", nullable: true),
                    version_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    motd = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    latency_ms = table.Column<int>(type: "integer", nullable: true),
                    last_checked_at = table.Column<long>(type: "bigint", nullable: true),
                    last_success_at = table.Column<long>(type: "bigint", nullable: true),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_statuses", x => x.server_id);
                    table.ForeignKey(
                        name: "FK_server_statuses_server_manifests_server_id",
                        column: x => x.server_id,
                        principalTable: "server_manifests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "server_statuses");
        }
    }
}

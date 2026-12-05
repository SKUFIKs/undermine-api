using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddServerStatistics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "metrics_checked_at",
                table: "server_statuses",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "metrics_error",
                table: "server_statuses",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "metrics_last_success_at",
                table: "server_statuses",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "mspt",
                table: "server_statuses",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "online_since",
                table: "server_statuses",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "tick_count",
                table: "server_statuses",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "tick_sum",
                table: "server_statuses",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "tps",
                table: "server_statuses",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "uptime_seconds",
                table: "server_statuses",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "metrics_skip_tls_verify",
                table: "server_manifests",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "metrics_url",
                table: "server_manifests",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "server_metric_samples",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    server_id = table.Column<long>(type: "bigint", nullable: false),
                    recorded_at = table.Column<long>(type: "bigint", nullable: false),
                    is_online = table.Column<bool>(type: "boolean", nullable: false),
                    players_online = table.Column<int>(type: "integer", nullable: true),
                    players_max = table.Column<int>(type: "integer", nullable: true),
                    tps = table.Column<double>(type: "double precision", nullable: true),
                    mspt = table.Column<double>(type: "double precision", nullable: true),
                    uptime_seconds = table.Column<long>(type: "bigint", nullable: true),
                    api_uptime_seconds = table.Column<long>(type: "bigint", nullable: true),
                    latency_ms = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_metric_samples", x => x.id);
                    table.ForeignKey(
                        name: "FK_server_metric_samples_server_manifests_server_id",
                        column: x => x.server_id,
                        principalTable: "server_manifests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_server_metric_samples_server_id_recorded_at",
                table: "server_metric_samples",
                columns: new[] { "server_id", "recorded_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "server_metric_samples");

            migrationBuilder.DropColumn(
                name: "metrics_checked_at",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "metrics_error",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "metrics_last_success_at",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "mspt",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "online_since",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "tick_count",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "tick_sum",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "tps",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "uptime_seconds",
                table: "server_statuses");

            migrationBuilder.DropColumn(
                name: "metrics_skip_tls_verify",
                table: "server_manifests");

            migrationBuilder.DropColumn(
                name: "metrics_url",
                table: "server_manifests");
        }
    }
}

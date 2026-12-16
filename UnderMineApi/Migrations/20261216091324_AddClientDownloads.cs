using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddClientDownloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "client_download_artifacts",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    variant = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    title = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    download_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    mirror_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    s3_key = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    notes = table.Column<string>(type: "text", nullable: true),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_download_artifacts", x => x.id);
                });

            migrationBuilder.InsertData(
                table: "global_settings",
                columns: new[] { "setting_key", "setting_value" },
                values: new object[,]
                {
                    { "ClientDownloadsDisabledMessage", "Выдача клиента временно закрыта. Следите за новостями." },
                    { "ClientDownloadsEnabled", "false" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_client_download_artifacts_platform_variant",
                table: "client_download_artifacts",
                columns: new[] { "platform", "variant" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "client_download_artifacts");

            migrationBuilder.DeleteData(
                table: "global_settings",
                keyColumn: "setting_key",
                keyValue: "ClientDownloadsDisabledMessage");

            migrationBuilder.DeleteData(
                table: "global_settings",
                keyColumn: "setting_key",
                keyValue: "ClientDownloadsEnabled");
        }
    }
}

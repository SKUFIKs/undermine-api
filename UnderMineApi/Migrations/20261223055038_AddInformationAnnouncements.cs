using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddInformationAnnouncements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "information_announcements",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "group"),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    chat_ids_json = table.Column<string>(type: "text", nullable: true),
                    target_roles_json = table.Column<string>(type: "text", nullable: true),
                    exclude_banned = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    last_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sent_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_information_announcements", x => x.id);
                    table.CheckConstraint("CK_information_announcements_kind", "kind IN ('group', 'direct')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_information_announcements_is_enabled_kind",
                table: "information_announcements",
                columns: new[] { "is_enabled", "kind" });

            migrationBuilder.CreateIndex(
                name: "IX_information_announcements_updated_at",
                table: "information_announcements",
                column: "updated_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "information_announcements");
        }
    }
}

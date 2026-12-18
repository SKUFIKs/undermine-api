using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramKnownChatsAndAnnouncements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "announce_on_open",
                table: "application_campaigns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "announcement_chat_ids_json",
                table: "application_campaigns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "announcement_text",
                table: "application_campaigns",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "telegram_known_chats",
                columns: table => new
                {
                    chat_id = table.Column<long>(type: "bigint", nullable: false),
                    chat_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    username = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    bot_status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    default_thread_id = table.Column<int>(type: "integer", nullable: true),
                    is_announcement_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telegram_known_chats", x => x.chat_id);
                    table.CheckConstraint("CK_telegram_known_chats_bot_status", "bot_status IN ('member', 'administrator', 'left', 'kicked')");
                    table.CheckConstraint("CK_telegram_known_chats_type", "chat_type IN ('group', 'supergroup', 'channel')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_telegram_known_chats_is_announcement_enabled_bot_status",
                table: "telegram_known_chats",
                columns: new[] { "is_announcement_enabled", "bot_status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "telegram_known_chats");

            migrationBuilder.DropColumn(
                name: "announce_on_open",
                table: "application_campaigns");

            migrationBuilder.DropColumn(
                name: "announcement_chat_ids_json",
                table: "application_campaigns");

            migrationBuilder.DropColumn(
                name: "announcement_text",
                table: "application_campaigns");
        }
    }
}

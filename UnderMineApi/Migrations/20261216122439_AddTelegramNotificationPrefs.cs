using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramNotificationPrefs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "telegram_notification_prefs",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    login_new_ip = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    password_changed = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    ban_events = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    is_bot_blocked = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telegram_notification_prefs", x => x.user_id);
                    table.ForeignKey(
                        name: "FK_telegram_notification_prefs_user_accounts_user_id",
                        column: x => x.user_id,
                        principalTable: "user_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "telegram_notification_prefs");
        }
    }
}

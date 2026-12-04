using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_telegram_verified",
                table: "user_accounts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "telegram_id",
                table: "user_accounts",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "telegram_linked_at",
                table: "user_accounts",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "telegram_username",
                table: "user_accounts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            // Existing players and bootstrap administrators must keep working after the
            // upgrade. Only accounts created after this migration start unverified when
            // TelegramBot:VerificationRequired is enabled.
            migrationBuilder.Sql("UPDATE user_accounts SET is_telegram_verified = TRUE;");

            migrationBuilder.CreateTable(
                name: "telegram_verifications",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    challenge_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    purpose = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    link_token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    pending_telegram_id = table.Column<long>(type: "bigint", nullable: true),
                    pending_telegram_username = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    code_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_ip = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telegram_verifications", x => x.id);
                    table.ForeignKey(
                        name: "FK_telegram_verifications_user_accounts_user_id",
                        column: x => x.user_id,
                        principalTable: "user_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_user_accounts_telegram_id",
                table: "user_accounts",
                column: "telegram_id",
                unique: true,
                filter: "telegram_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_telegram_verifications_challenge_id",
                table: "telegram_verifications",
                column: "challenge_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_telegram_verifications_link_token_hash",
                table: "telegram_verifications",
                column: "link_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_telegram_verifications_pending_telegram_id",
                table: "telegram_verifications",
                column: "pending_telegram_id");

            migrationBuilder.CreateIndex(
                name: "IX_telegram_verifications_user_id",
                table: "telegram_verifications",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_telegram_verifications_user_id_created_at",
                table: "telegram_verifications",
                columns: new[] { "user_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "telegram_verifications");

            migrationBuilder.DropIndex(
                name: "IX_user_accounts_telegram_id",
                table: "user_accounts");

            migrationBuilder.DropColumn(
                name: "is_telegram_verified",
                table: "user_accounts");

            migrationBuilder.DropColumn(
                name: "telegram_id",
                table: "user_accounts");

            migrationBuilder.DropColumn(
                name: "telegram_linked_at",
                table: "user_accounts");

            migrationBuilder.DropColumn(
                name: "telegram_username",
                table: "user_accounts");
        }
    }
}

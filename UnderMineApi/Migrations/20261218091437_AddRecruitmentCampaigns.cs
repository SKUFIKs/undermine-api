using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddRecruitmentCampaigns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "application_campaigns",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    slug = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "draft"),
                    grants_access = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    require_linked_account = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    max_approved = table.Column<int>(type: "integer", nullable: true),
                    allow_resubmit_after_reject = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    resubmit_cooldown_hours = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    welcome_message = table.Column<string>(type: "text", nullable: true),
                    approved_message = table.Column<string>(type: "text", nullable: true),
                    rejected_message = table.Column<string>(type: "text", nullable: true),
                    starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_application_campaigns", x => x.id);
                    table.CheckConstraint("CK_application_campaigns_status", "status IN ('draft', 'open', 'paused', 'closed', 'archived')");
                });

            migrationBuilder.CreateTable(
                name: "application_questions",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    campaign_id = table.Column<long>(type: "bigint", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    help_text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    question_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    is_required = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    config_json = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_application_questions", x => x.id);
                    table.CheckConstraint("CK_application_questions_sort_order", "sort_order >= 0");
                    table.CheckConstraint("CK_application_questions_type", "question_type IN ('text', 'number', 'single_choice', 'multi_choice', 'confirm')");
                    table.ForeignKey(
                        name: "FK_application_questions_application_campaigns_campaign_id",
                        column: x => x.campaign_id,
                        principalTable: "application_campaigns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "applications",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    campaign_id = table.Column<long>(type: "bigint", nullable: false),
                    telegram_id = table.Column<long>(type: "bigint", nullable: false),
                    telegram_username = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    user_id = table.Column<long>(type: "bigint", nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "pending"),
                    admin_note = table.Column<string>(type: "text", nullable: true),
                    decision_comment = table.Column<string>(type: "text", nullable: true),
                    reviewed_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_applications", x => x.id);
                    table.CheckConstraint("CK_applications_status", "status IN ('pending', 'in_review', 'approved', 'rejected', 'withdrawn')");
                    table.ForeignKey(
                        name: "FK_applications_application_campaigns_campaign_id",
                        column: x => x.campaign_id,
                        principalTable: "application_campaigns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_applications_user_accounts_user_id",
                        column: x => x.user_id,
                        principalTable: "user_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "access_grants",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    telegram_id = table.Column<long>(type: "bigint", nullable: true),
                    user_id = table.Column<long>(type: "bigint", nullable: true),
                    source_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "manual"),
                    campaign_id = table.Column<long>(type: "bigint", nullable: true),
                    application_id = table.Column<long>(type: "bigint", nullable: true),
                    granted_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_access_grants", x => x.id);
                    table.CheckConstraint("CK_access_grants_identity", "telegram_id IS NOT NULL OR user_id IS NOT NULL");
                    table.CheckConstraint("CK_access_grants_source_type", "source_type IN ('campaign', 'manual')");
                    table.ForeignKey(
                        name: "FK_access_grants_application_campaigns_campaign_id",
                        column: x => x.campaign_id,
                        principalTable: "application_campaigns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_access_grants_applications_application_id",
                        column: x => x.application_id,
                        principalTable: "applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_access_grants_user_accounts_user_id",
                        column: x => x.user_id,
                        principalTable: "user_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "application_answers",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    application_id = table.Column<long>(type: "bigint", nullable: false),
                    question_id = table.Column<long>(type: "bigint", nullable: true),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    question_title_snapshot = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    answer_text = table.Column<string>(type: "text", nullable: false),
                    answer_json = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_application_answers", x => x.id);
                    table.ForeignKey(
                        name: "FK_application_answers_application_questions_question_id",
                        column: x => x.question_id,
                        principalTable: "application_questions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_application_answers_applications_application_id",
                        column: x => x.application_id,
                        principalTable: "applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "global_settings",
                columns: new[] { "setting_key", "setting_value" },
                values: new object[,]
                {
                    { "AccessGateEnabled", "false" },
                    { "AccessGateMessage", "Доступ ограничен. Подайте заявку через Telegram-бота командой /apply." },
                    { "AccessGateProtectCleanArchives", "true" },
                    { "AccessGateProtectDownloads", "true" }
                });

            migrationBuilder.InsertData(
                table: "role_permissions",
                columns: new[] { "permission", "role" },
                values: new object[,]
                {
                    { "applications.manage", "moderator" },
                    { "applications.view", "moderator" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_access_grants_application_id",
                table: "access_grants",
                column: "application_id");

            migrationBuilder.CreateIndex(
                name: "IX_access_grants_campaign_id",
                table: "access_grants",
                column: "campaign_id");

            migrationBuilder.CreateIndex(
                name: "IX_access_grants_revoked_at_expires_at",
                table: "access_grants",
                columns: new[] { "revoked_at", "expires_at" });

            migrationBuilder.CreateIndex(
                name: "IX_access_grants_telegram_id",
                table: "access_grants",
                column: "telegram_id");

            migrationBuilder.CreateIndex(
                name: "IX_access_grants_user_id",
                table: "access_grants",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_application_answers_application_id_sort_order",
                table: "application_answers",
                columns: new[] { "application_id", "sort_order" });

            migrationBuilder.CreateIndex(
                name: "IX_application_answers_question_id",
                table: "application_answers",
                column: "question_id");

            migrationBuilder.CreateIndex(
                name: "IX_application_campaigns_slug",
                table: "application_campaigns",
                column: "slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_application_campaigns_status_updated_at",
                table: "application_campaigns",
                columns: new[] { "status", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "IX_application_questions_campaign_id_sort_order",
                table: "application_questions",
                columns: new[] { "campaign_id", "sort_order" });

            migrationBuilder.CreateIndex(
                name: "IX_applications_campaign_id_status",
                table: "applications",
                columns: new[] { "campaign_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_applications_campaign_id_telegram_id",
                table: "applications",
                columns: new[] { "campaign_id", "telegram_id" },
                unique: true,
                filter: "status IN ('pending', 'in_review')");

            migrationBuilder.CreateIndex(
                name: "IX_applications_telegram_id",
                table: "applications",
                column: "telegram_id");

            migrationBuilder.CreateIndex(
                name: "IX_applications_user_id",
                table: "applications",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "access_grants");

            migrationBuilder.DropTable(
                name: "application_answers");

            migrationBuilder.DropTable(
                name: "application_questions");

            migrationBuilder.DropTable(
                name: "applications");

            migrationBuilder.DropTable(
                name: "application_campaigns");

            migrationBuilder.DeleteData(
                table: "global_settings",
                keyColumn: "setting_key",
                keyValue: "AccessGateEnabled");

            migrationBuilder.DeleteData(
                table: "global_settings",
                keyColumn: "setting_key",
                keyValue: "AccessGateMessage");

            migrationBuilder.DeleteData(
                table: "global_settings",
                keyColumn: "setting_key",
                keyValue: "AccessGateProtectCleanArchives");

            migrationBuilder.DeleteData(
                table: "global_settings",
                keyColumn: "setting_key",
                keyValue: "AccessGateProtectDownloads");

            migrationBuilder.DeleteData(
                table: "role_permissions",
                keyColumns: new[] { "permission", "role" },
                keyValues: new object[] { "applications.manage", "moderator" });

            migrationBuilder.DeleteData(
                table: "role_permissions",
                keyColumns: new[] { "permission", "role" },
                keyValues: new object[] { "applications.view", "moderator" });
        }
    }
}
